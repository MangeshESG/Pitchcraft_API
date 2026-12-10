using System.Text.RegularExpressions;

namespace PitchGenApi.Helpers
{
    /// <summary>
    /// Email formats as data.
    ///
    /// A format is a template over five tokens — {first}, {last}, {f}, {l},
    /// {m} (first, last and middle initials) — joined by nothing, ".", "_" or
    /// "-". "{f}{last}" is jsmith, "{first}.{last}" is john.smith. This
    /// replaces the 19 hard-coded names in ExtensionRepository, the 19-arm
    /// switch that rendered them and the if/else chain that read them back,
    /// which only understood two-word names.
    ///
    /// The two operations are each other's inverse and are all the pattern
    /// stage needs: <see cref="Render"/> turns a template and a name into an
    /// address, and <see cref="Detect"/> renders every template for a name and
    /// returns those that produce a given address. A new format is one more
    /// string in <see cref="All"/>.
    /// </summary>
    public static class EmailPatternTemplates
    {
        /// <summary>
        /// Every template the stage can learn or generate, roughly from most to
        /// least common in B2B mail. The order is also the tie-break when two
        /// templates have the same evidence.
        /// </summary>
        public static readonly IReadOnlyList<string> All = new[]
        {
            "{first}.{last}",
            "{f}{last}",
            "{first}",
            "{first}{last}",
            "{first}_{last}",
            "{f}.{last}",
            "{first}{l}",
            "{first}.{l}",
            "{last}.{first}",
            "{last}{f}",
            "{first}-{last}",
            "{last}",
            "{last}{first}",
            "{last}_{first}",
            "{f}_{last}",
            "{first}_{l}",
            "{last}.{f}",
            "{last}_{f}",
            "{l}{first}",
            "{l}.{first}",
            "{l}_{first}",
            "{f}{l}",
            "{f}{m}{last}",
            "{first}.{m}.{last}",
            "{f}{m}{l}"
        };

        private static readonly HashSet<string> Known = new(All, StringComparer.Ordinal);

        /// <summary>
        /// Shared or departmental mailboxes. They match no name, so learning
        /// from them would teach a domain nonsense; they are never generated
        /// either.
        /// </summary>
        private static readonly HashSet<string> RoleAccounts = new(StringComparer.OrdinalIgnoreCase)
        {
            "info", "sales", "support", "hello", "hi", "admin", "administrator", "careers", "jobs", "hr",
            "noreply", "no-reply", "donotreply", "contact", "contactus", "office", "team", "enquiries",
            "enquiry", "inquiries", "inquiry", "marketing", "help", "billing", "accounts", "finance",
            "service", "customerservice", "press", "media", "webmaster", "postmaster", "mail", "reception",
            "general", "bookings", "booking", "events", "partners", "legal", "privacy", "security", "it",
            "recruitment", "talent", "orders", "team", "pr", "newsletter", "feedback"
        };

        public static bool IsKnown(string? template) =>
            template != null && Known.Contains(template);

        public static bool IsRoleAccount(string? localPart) =>
            !string.IsNullOrWhiteSpace(localPart) &&
            RoleAccounts.Contains(localPart.Split('+')[0]);

        /// <summary>
        /// The local part a template produces for one reading of a name, or
        /// null when the template needs a piece the name does not have (a
        /// surname, a middle name).
        /// </summary>
        public static string? Render(string template, string first, string last, string? middle)
        {
            if (!IsKnown(template) || string.IsNullOrEmpty(first))
                return null;

            if (template.Contains("{last}") || template.Contains("{l}"))
            {
                if (string.IsNullOrEmpty(last))
                    return null;
            }

            if (template.Contains("{m}") && string.IsNullOrEmpty(middle))
                return null;

            var local = template
                .Replace("{first}", first)
                .Replace("{last}", last)
                .Replace("{f}", first[..1])
                .Replace("{l}", string.IsNullOrEmpty(last) ? "" : last[..1])
                .Replace("{m}", string.IsNullOrEmpty(middle) ? "" : middle[..1]);

            return local.Length == 0 ? null : local;
        }

        /// <summary>The address a template produces for the canonical reading of a name.</summary>
        public static string? RenderAddress(string template, PersonName name, string domain)
        {
            var local = Render(template, name.First, name.Last, name.Middle);

            return local == null ? null : local + "@" + domain;
        }

        /// <summary>
        /// Every template that produces this local part for this name, under any
        /// reading of the name. Empty when none does — a role account, a
        /// nickname, a number added to dodge a clash — and then nothing is
        /// learned: a pattern we could not recognise is not one we should invent.
        ///
        /// Plus-addressing ("john+news") is ignored. A trailing number
        /// ("john.smith2") is not: it means the plain form belonged to somebody
        /// else, and the pattern for the next person is still the plain one, but
        /// this address is not evidence of it.
        /// </summary>
        public static IReadOnlyList<string> Detect(PersonName name, string? localPart)
        {
            if (string.IsNullOrWhiteSpace(localPart))
                return Array.Empty<string>();

            var local = localPart.Trim().ToLowerInvariant().Split('+')[0];

            if (IsRoleAccount(local))
                return Array.Empty<string>();

            var matches = new List<string>();

            foreach (var template in All)
            {
                if (Matches(template, name, local))
                    matches.Add(template);
            }

            return matches;
        }

        private static bool Matches(string template, PersonName name, string local)
        {
            foreach (var first in name.FirstVariants)
            {
                // A template that needs no surname is tried once with an empty one.
                var lasts = name.LastVariants.Count > 0 ? name.LastVariants : new[] { "" };

                foreach (var last in lasts)
                {
                    if (Render(template, first, last, name.Middle) == local)
                        return true;
                }
            }

            return false;
        }

        private static readonly Regex TokenAliases = new(
            @"\{?\s*(first[\s_]*initial|last[\s_]*initial|middle[\s_]*initial|first[\s_]*name|given[\s_]*name|last[\s_]*name|family[\s_]*name|surname|fname|lname|first|last|fi|li|mi|f|l|m)\s*\}?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Reads a format someone else wrote — the AI's JSON, an admin's
        /// override — into one of <see cref="All"/>. Accepts our own notation,
        /// Hunter's ("{first}.{last}") and the common spellings a model invents
        /// ("{firstname}.{lastname}", "first_initial+last_name", "flast").
        /// Returns null for anything it cannot map with certainty.
        /// </summary>
        public static string? NormaliseTemplate(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            var text = raw.Trim().ToLowerInvariant();

            var at = text.IndexOf('@');
            if (at >= 0)
                text = text[..at];

            if (IsKnown(text))
                return text;

            // Shorthand with no braces, as people write it.
            var shorthand = text switch
            {
                "flast" or "firstinitiallastname" => "{f}{last}",
                "first.last" or "firstname.lastname" => "{first}.{last}",
                "firstlast" or "firstnamelastname" => "{first}{last}",
                "first_last" or "firstname_lastname" => "{first}_{last}",
                "first" or "firstname" => "{first}",
                "last" or "lastname" => "{last}",
                "f.last" => "{f}.{last}",
                "firstl" => "{first}{l}",
                "lastf" => "{last}{f}",
                "last.first" => "{last}.{first}",
                "first-last" => "{first}-{last}",
                _ => null
            };

            if (shorthand != null)
                return shorthand;

            if (!text.Contains('{'))
                return null;

            var normalised = TokenAliases.Replace(text.Replace("+", ""), match =>
            {
                var token = Regex.Replace(match.Groups[1].Value, @"[\s_]", "");

                return token switch
                {
                    "firstname" or "fname" or "first" or "givenname" => "{first}",
                    "lastname" or "lname" or "last" or "surname" or "familyname" => "{last}",
                    "firstinitial" or "fi" or "f" => "{f}",
                    "lastinitial" or "li" or "l" => "{l}",
                    "middleinitial" or "mi" or "m" => "{m}",
                    _ => match.Value
                };
            });

            normalised = normalised.Replace(" ", "");

            return IsKnown(normalised) ? normalised : null;
        }
    }
}
