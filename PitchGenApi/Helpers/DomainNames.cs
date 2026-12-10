namespace PitchGenApi.Helpers
{
    /// <summary>
    /// Turning anything domain-shaped into a bare domain, and knowing which
    /// domains can never be somebody's employer.
    ///
    /// Moved out of HunterEmailService, where it was private, because the known
    /// email pattern stage needs exactly the same reading: a pattern learned
    /// for "gmail.com" or "linkedin.com" would be worse than no pattern at all.
    /// One list, so the two can never disagree about what counts as a company.
    /// </summary>
    public static class DomainNames
    {
        /// <summary>
        /// Hosts that are never an employer: mailbox providers, social networks,
        /// profile and directory sites, and the contact databases themselves.
        ///
        /// The extension falls back to a company's LinkedIn URL when it cannot
        /// scrape a website, and "linkedin.com" is a perfectly well-formed
        /// domain - so without this list every such contact was searched at
        /// linkedin.com, which of course has none of them.
        ///
        /// Subdomains are matched too, so "in.linkedin.com" is caught as well.
        /// </summary>
        public static readonly HashSet<string> NonCompanyDomains =
            new(StringComparer.OrdinalIgnoreCase)
            {
                // Mailbox providers
                "gmail.com", "googlemail.com", "yahoo.com", "yahoo.co.uk",
                "hotmail.com", "hotmail.co.uk", "outlook.com", "live.com",
                "msn.com", "aol.com", "icloud.com", "me.com", "mac.com",
                "protonmail.com", "proton.me", "gmx.com", "gmx.de",
                "mail.com", "yandex.com", "zoho.com", "qq.com", "163.com",
                "yahoo.in", "yahoo.co.in", "rediffmail.com", "hotmail.in",
                "outlook.in", "live.in", "ymail.com", "rocketmail.com",

                // Social and profile sites
                "linkedin.com", "lnkd.in", "facebook.com", "fb.com",
                "twitter.com", "x.com", "instagram.com", "youtube.com",
                "tiktok.com", "threads.net", "github.com", "gitlab.com",
                "medium.com", "substack.com", "about.me", "linktr.ee",

                // Site builders and blog hosts
                "wordpress.com", "wixsite.com", "wix.com", "blogspot.com",
                "squarespace.com", "weebly.com", "godaddysites.com",
                "sites.google.com", "notion.site", "carrd.co",

                // Directories, job boards and contact databases
                "crunchbase.com", "bloomberg.com", "glassdoor.com",
                "indeed.com", "monster.com", "ziprecruiter.com",
                "wellfound.com", "angel.co", "zoominfo.com", "rocketreach.co",
                "apollo.io", "signalhire.com", "lusha.com", "hunter.io",
                "contactout.com", "seamless.ai", "leadiq.com", "uplead.com",
                "theorg.com", "owler.com", "dnb.com"
            };

        /// <summary>
        /// Reduces anything domain-shaped - "https://www.acme.com/about",
        /// "ACME.com", "acme.com:443" - to "acme.com". Returns null for text
        /// that is not a domain at all, and for any host that cannot be an
        /// employer (see <see cref="NonCompanyDomains"/>).
        /// </summary>
        public static string? NormaliseDomain(string? value)
        {
            var text = NormaliseHost(value);

            return text == null || IsNonCompanyDomain(text) ? null : text;
        }

        /// <summary>
        /// The same reduction without the employer check, for the cases where
        /// the caller wants to know the host even when it is a free mailbox
        /// (to refuse it by name rather than to lose it silently).
        /// </summary>
        public static string? NormaliseHost(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            var text = value.Trim();

            // Strip a scheme, then any path, query or fragment.
            var schemeEnd = text.IndexOf("//", StringComparison.Ordinal);
            if (schemeEnd >= 0)
                text = text[(schemeEnd + 2)..];

            foreach (var separator in new[] { '/', '?', '#' })
            {
                var at = text.IndexOf(separator);
                if (at >= 0)
                    text = text[..at];
            }

            // Credentials and ports are not part of the domain. This also turns
            // a whole address into its domain.
            var credentials = text.LastIndexOf('@');
            if (credentials >= 0)
                text = text[(credentials + 1)..];

            var port = text.IndexOf(':');
            if (port >= 0)
                text = text[..port];

            text = text.Trim().Trim('.').ToLowerInvariant();

            if (text.StartsWith("www.", StringComparison.Ordinal))
                text = text[4..];

            // A domain has a dot, a label after it, and no whitespace.
            var lastDot = text.LastIndexOf('.');

            if (text.Length == 0 ||
                text.Any(char.IsWhiteSpace) ||
                lastDot <= 0 ||
                lastDot >= text.Length - 1)
            {
                return null;
            }

            return text;
        }

        /// <summary>
        /// Whether a normalised domain is on the never-an-employer list, either
        /// exactly or as a subdomain of one ("in.linkedin.com").
        /// </summary>
        public static bool IsNonCompanyDomain(string domain)
        {
            if (NonCompanyDomains.Contains(domain))
                return true;

            return NonCompanyDomains.Any(blocked =>
                domain.EndsWith("." + blocked, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>The part of an address after the last @, or null.</summary>
        public static string? DomainOfEmail(string? email)
        {
            var at = email?.LastIndexOf('@') ?? -1;

            return at >= 0 && at < email!.Length - 1
                ? email[(at + 1)..].Trim().ToLowerInvariant()
                : null;
        }

        /// <summary>The part of an address before the last @, lower case, or null.</summary>
        public static string? LocalPartOf(string? email)
        {
            var at = email?.LastIndexOf('@') ?? -1;

            return at > 0
                ? email![..at].Trim().ToLowerInvariant()
                : null;
        }

        /// <summary>
        /// The country a country-code top-level domain implies: "acme.in" is
        /// "IN", "acme.co.uk" is "GB". Null for generic endings such as .com,
        /// and for the few ccTLDs sold as generic names (.io, .co, .ai, .me, .tv).
        /// </summary>
        public static string? RegionHintOf(string domain)
        {
            var lastDot = domain.LastIndexOf('.');

            if (lastDot < 0 || lastDot >= domain.Length - 1)
                return null;

            var tld = domain[(lastDot + 1)..].ToLowerInvariant();

            if (tld.Length != 2 || GenericCountryCodes.Contains(tld))
                return null;

            return tld == "uk" ? "GB" : tld.ToUpperInvariant();
        }

        private static readonly HashSet<string> GenericCountryCodes =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "io", "co", "ai", "me", "tv", "fm", "ly", "gg", "to", "cc", "ws", "so", "sh", "vc", "app"
            };
    }
}
