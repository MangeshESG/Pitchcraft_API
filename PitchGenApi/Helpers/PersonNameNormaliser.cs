using System.Globalization;
using System.Text;

namespace PitchGenApi.Helpers
{
    /// <summary>
    /// A person's name reduced to the pieces an email address is built from.
    ///
    /// <c>First</c> and <c>Last</c> are the canonical forms an address is
    /// rendered with. The variant lists hold every other reading that a real
    /// mailbox might use — "mary-jane" and "maryjane", "van der berg",
    /// "vanderberg" and "berg" — and are what <see cref="EmailPatternTemplates.Detect"/>
    /// tries when it reads a pattern out of an address someone else found.
    /// The canonical form is always the first entry of its list.
    /// </summary>
    public sealed record PersonName(
        IReadOnlyList<string> FirstVariants,
        IReadOnlyList<string> LastVariants,
        string? Middle)
    {
        public string First => FirstVariants[0];

        /// <summary>Empty for a one-word name, which can only use first-name templates.</summary>
        public string Last => LastVariants.Count > 0 ? LastVariants[0] : "";

        public bool HasLast => LastVariants.Count > 0;
    }

    /// <summary>
    /// Cleans a person's name into <see cref="PersonName"/>.
    ///
    /// Everything the pattern stage learns or generates goes through here, so a
    /// rule wrong in here is wrong in every observation recorded while it was in
    /// force. That is why it is versioned: <see cref="NormVersion"/> is stored on
    /// every observation, and a fixed rule can be re-run over the history it
    /// produced instead of living with it.
    ///
    /// The old FindEmailPattern took the first two words of the name and called
    /// the second one the surname. That is wrong for most Spanish names, many
    /// Indian ones and every "van der" — so here a name of three or more words
    /// produces several surname readings, and the address decides which one was
    /// meant.
    /// </summary>
    public static class PersonNameNormaliser
    {
        /// <summary>Bump whenever a rule below changes what a name normalises to.</summary>
        public const short NormVersion = 1;

        private static readonly HashSet<string> Honorifics = new(StringComparer.OrdinalIgnoreCase)
        {
            "mr", "mrs", "ms", "miss", "mx", "dr", "prof", "professor", "sir", "dame",
            "rev", "fr", "hon", "shri", "smt", "sri", "kumari", "capt", "col", "gen", "lt", "eng", "er", "adv", "ca"
        };

        private static readonly HashSet<string> Suffixes = new(StringComparer.OrdinalIgnoreCase)
        {
            "jr", "sr", "ii", "iii", "iv", "phd", "md", "mba", "cpa", "cfa", "pmp", "esq", "msc", "bsc",
            "ma", "ba", "llb", "llm", "frcs", "obe", "mbe", "cbe", "dds", "rn", "pe", "ceng", "facca", "aca", "acca"
        };

        /// <summary>Lower-case surname particles that belong to the word after them.</summary>
        private static readonly HashSet<string> Particles = new(StringComparer.OrdinalIgnoreCase)
        {
            "van", "von", "de", "der", "den", "da", "di", "del", "della", "la", "le", "du", "dos", "das",
            "do", "bin", "binti", "al", "el", "st", "ter", "ten", "mac", "mc"
        };

        /// <summary>
        /// Parses a name. Prefers the separate first and last name fields, which
        /// a person typed, over splitting a display name, which is a guess.
        /// Returns null when there is no usable Latin-script first name — a name
        /// in another script cannot be matched against an ASCII mailbox without
        /// a transliteration table, and a wrong transliteration would teach the
        /// domain a wrong pattern.
        /// </summary>
        public static PersonName? Parse(string? firstName, string? lastName, string? fullName)
        {
            List<string> firstTokens;
            List<string> lastTokens;
            string? middle = null;

            var givenFirst = Tokens(firstName);
            var givenLast = Tokens(lastName);

            if (givenFirst.Count > 0 && givenLast.Count > 0)
            {
                firstTokens = new List<string> { givenFirst[0] };
                if (givenFirst.Count > 1)
                    middle = givenFirst[1];
                lastTokens = givenLast;
            }
            else
            {
                var tokens = Tokens(SwapCommaName(fullName));

                if (tokens.Count == 0)
                    tokens = givenFirst.Count > 0 ? givenFirst : givenLast;

                if (tokens.Count == 0)
                    return null;

                firstTokens = new List<string> { tokens[0] };

                if (tokens.Count == 1)
                {
                    lastTokens = new List<string>();
                }
                else
                {
                    // Everything from the first particle on is the surname; with
                    // no particle, the last word is, and anything between is a
                    // middle name or the first part of a compound surname.
                    var particleAt = tokens.FindIndex(1, t => Particles.Contains(t));

                    if (particleAt > 0 && particleAt < tokens.Count - 1)
                    {
                        lastTokens = tokens.Skip(particleAt).ToList();
                        if (particleAt > 1)
                            middle = tokens[1];
                    }
                    else if (tokens.Count == 2)
                    {
                        lastTokens = new List<string> { tokens[1] };
                    }
                    else
                    {
                        // "Juan Carlos Garcia Lopez", "Rahul Kumar Sharma":
                        // the surname is the last word, the last two words, or
                        // the second word. Offer all three, most likely first.
                        lastTokens = tokens.Skip(1).ToList();
                        middle = tokens[1];
                    }
                }
            }

            var firstVariants = WordVariants(firstTokens);

            if (firstVariants.Count == 0)
                return null;

            var lastVariants = SurnameVariants(lastTokens);

            var middleInitial = string.IsNullOrEmpty(middle) ? null : Clean(middle);

            return new PersonName(
                firstVariants,
                lastVariants,
                string.IsNullOrEmpty(middleInitial) ? null : middleInitial);
        }

        /// <summary>
        /// "Smith, John" is "John Smith". Only when what follows the comma is a
        /// name rather than a suffix: "John Smith, PhD" stays as it is.
        /// </summary>
        private static string? SwapCommaName(string? fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName) || !fullName.Contains(','))
                return fullName;

            var parts = fullName.Split(',', 2);
            var after = parts[1].Trim().Trim('.');

            if (after.Length == 0 || Suffixes.Contains(after.Split(' ')[0].Trim('.')))
                return parts[0];

            return after + " " + parts[0];
        }

        /// <summary>
        /// The words of a name, cleaned, with brackets, honorifics, suffixes and
        /// initials-only words removed.
        /// </summary>
        private static List<string> Tokens(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return new List<string>();

            var text = RemoveBracketed(value);

            return text
                .Split(new[] { ' ', '\t', ',', '/', '|' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(word => word.Trim().Trim('.', '"', '\''))
                .Where(word => word.Length > 0)
                .Where(word => !Honorifics.Contains(word.Trim('.')) && !Suffixes.Contains(word.Trim('.')))
                .Select(word => word.ToLowerInvariant())
                .Where(word => Clean(word).Length > 0)
                .ToList();
        }

        private static string RemoveBracketed(string value)
        {
            var builder = new StringBuilder(value.Length);
            var depth = 0;

            foreach (var ch in value)
            {
                if (ch is '(' or '[' or '{') { depth++; continue; }
                if (ch is ')' or ']' or '}') { depth = Math.Max(0, depth - 1); continue; }
                if (depth == 0) builder.Append(ch);
            }

            return builder.ToString();
        }

        /// <summary>
        /// One word (or a hyphenated one) in every form a mailbox might spell it:
        /// joined, hyphenated, and its first part alone.
        /// </summary>
        private static List<string> WordVariants(List<string> tokens)
        {
            var result = new List<string>();

            if (tokens.Count == 0)
                return result;

            var raw = tokens[0];
            Add(result, Clean(raw.Replace("-", "")));
            Add(result, Clean(raw, keepHyphen: true));

            if (raw.Contains('-'))
            {
                foreach (var part in raw.Split('-', StringSplitOptions.RemoveEmptyEntries))
                    Add(result, Clean(part));
            }

            return result;
        }

        /// <summary>
        /// The surname readings, most likely first: the whole surname joined
        /// ("vanderberg", "smithjones"), the last word ("berg", "jones"), the
        /// first word of a multi-word surname ("garcia"), and the hyphenated form.
        /// </summary>
        private static List<string> SurnameVariants(List<string> tokens)
        {
            var result = new List<string>();

            if (tokens.Count == 0)
                return result;

            var startsWithParticle = Particles.Contains(tokens[0]);

            if (tokens.Count == 1)
            {
                return WordVariants(tokens);
            }

            if (startsWithParticle)
            {
                Add(result, Clean(string.Concat(tokens).Replace("-", "")));
                Add(result, Clean(tokens[^1].Replace("-", "")));
            }
            else
            {
                // A plain multi-word surname from a display name: the last word
                // is the commonest mailbox surname, then the joined form, then
                // the first word.
                Add(result, Clean(tokens[^1].Replace("-", "")));
                Add(result, Clean(string.Concat(tokens).Replace("-", "")));
                Add(result, Clean(tokens[0].Replace("-", "")));
            }

            foreach (var token in tokens.Where(t => t.Contains('-')))
                Add(result, Clean(token, keepHyphen: true));

            return result;
        }

        private static void Add(List<string> list, string value)
        {
            if (value.Length > 0 && !list.Contains(value))
                list.Add(value);
        }

        /// <summary>
        /// Lower case, accents removed, a handful of letters that do not
        /// decompose spelled out, and everything but a-z, 0-9 (and optionally
        /// the hyphen) dropped. "José" is "jose", "O'Brien" is "obrien",
        /// "Müller" is "muller", "Łukasz" is "lukasz".
        /// </summary>
        public static string Clean(string value, bool keepHyphen = false)
        {
            if (string.IsNullOrEmpty(value))
                return "";

            var lowered = value.ToLowerInvariant()
                .Replace("ß", "ss").Replace("æ", "ae").Replace("œ", "oe")
                .Replace("ø", "o").Replace("đ", "d").Replace("ð", "d")
                .Replace("ł", "l").Replace("þ", "th").Replace("ı", "i");

            var decomposed = lowered.Normalize(NormalizationForm.FormD);
            var builder = new StringBuilder(decomposed.Length);

            foreach (var ch in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                    continue;

                if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
                    builder.Append(ch);
                else if (keepHyphen && ch == '-')
                    builder.Append(ch);
            }

            return builder.ToString().Trim('-');
        }
    }
}
