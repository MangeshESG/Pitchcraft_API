namespace PitchGenApi.Model
{
    /// <summary>
    /// The instructions an admin can edit from the UI, and everything the page
    /// needs to describe one: its label, what it drives, and the placeholders
    /// the text may use. The text itself is only ever in app_prompt_settings -
    /// nothing is compiled in, so an unsaved prompt is simply empty.
    ///
    /// Adding a prompt here is all it takes for it to appear on the admin page
    /// — the controller and the service both iterate <see cref="All"/>.
    /// </summary>
    public static class PromptKeys
    {
        /// <summary>Email research behind the extension's unlock button.</summary>
        public const string FindEmail = "find_email";

        /// <summary>Audience Assurance: scores contacts against a saved targeting brief.</summary>
        public const string ContactFit = ValidationCheckTypes.ContactFit;

        /// <summary>Audience Assurance: checks the supplied record for structural problems.</summary>
        public const string DataIntegrity = ValidationCheckTypes.DataIntegrity;

        /// <summary>Audience Assurance: checks whether the contact is still current.</summary>
        public const string LiveContact = ValidationCheckTypes.LiveContact;

        /// <summary>Audience Assurance: fills or corrects the columns the user picked.</summary>
        public const string DataEnhancement = ValidationCheckTypes.DataEnhancement;

        public const string DeepSeekSearch = "deep_seek_search";

        public const string Insight = "insight";

        public static readonly string[] All =
        {
            FindEmail,
            ContactFit,
            DataIntegrity,
            LiveContact,
            DataEnhancement,
            DeepSeekSearch,
            Insight
        };

        public static bool IsKnown(string? key) =>
            !string.IsNullOrWhiteSpace(key) &&
            All.Any(known => string.Equals(known, key, StringComparison.OrdinalIgnoreCase));

        /// <summary>The canonical spelling of a key the caller may have cased differently.</summary>
        public static string Normalize(string key) =>
            All.FirstOrDefault(known => string.Equals(known, key, StringComparison.OrdinalIgnoreCase))
            ?? key;

        public static (string Label, string Description) Describe(string key) => Normalize(key) switch
        {
            FindEmail => (
                "Find email (extension unlock)",
                "The research instruction sent to the model when the browser extension unlocks a contact's email address. It also asks for the company website, industry and size, so keep the JSON output block intact."),
            ContactFit => (
                "Target Audience Match (Audience Assurance)",
                "Scores selected contacts against the saved targeting brief. {brief} is replaced with the brief the user picked and {company_intelligence} with what we already know about those companies — leaving that placeholder out means every company gets researched again, which is what web search costs money for. Keep the JSON output block intact."),
            DataIntegrity => (
                "Data Integrity Check (Audience Assurance)",
                "Checks the supplied record for missing fields, generic or malformed emails, contaminated names and titles, domain mismatches and duplicates. Runs with web search off, so it stays nearly free. The rule that comments contain problems only is what keeps the column readable — don't soften it. Keep the JSON output block intact."),
            DataEnhancement => (
                "Customisable Data Enhancement (Audience Assurance)",
                "Fills in or corrects whichever columns the user picked for that run. {target_fields} is replaced with those columns and what each one is for, and {user_instructions} with what the user typed into the run panel \u2014 so this text is the standing part of the instruction and theirs is the specific part. The rule that every proposed value carries its evidence is what makes the Accept button safe to click; don't soften it. Keep the JSON output block intact."),
            LiveContact => (
                "Employment Match (Audience Assurance)",
                "Checks against current public evidence whether the person is still at that company in that role. This is the most search-heavy check, so the instruction to reuse evidence across contacts at the same employer is doing real work. Keep the JSON output block intact."),
            DeepSeekSearch => (
                "DeepSeek Search query (Insights)",
                "Not a prompt \u2014 the search query template for the first step of an Insights run. It is sent to DeepSeek's Search API as the query, so write it as you would type it into a search box, with search operators (site:, after:, lang:, -\"phrase\") rather than instructions; the engine matches it against page text and ignores anything that reads as a request. One query is built per subject: per organisation it is filled with {company} and {domain} and the per-person placeholders are empty, per contact every placeholder is filled. The research question is sent alongside it as ori_question, so it does not need to be in the query. Anything that has to be enforced \u2014 excluding rumours, date windows beyond after:/before: \u2014 belongs in the Insight prompt, which is what reads the results."),
            Insight => (
                "Insight (Qwen check and answer)",
                "Second step of an Insights run, and the only one that reasons: {web_searched_data} arrives as DeepSeek search results \u2014 titles, dated summaries, links, a relevance score and a source-authority tier \u2014 which this prompt checks against its own web search before writing the answer saved into the chosen custom attribute. Every rule that has to be enforced belongs here, because the search step is an engine that cannot be instructed. Keep the JSON output block intact: the \"ID\", \"Insight confidence\", \"Insight suggestions\" (\"field\", \"suggested\", \"items\") and \"confirmed_fields\" names are what the parser reads."),
            _ => (key, "")
        };

        /// <summary>
        /// Placeholders the text may contain. They are replaced with the
        /// contact's details at send time; anything the caller did not send
        /// becomes <see cref="FindEmailPrompt.MissingValue"/>.
        /// </summary>
        public static string[] Placeholders(string key) => Normalize(key) switch
        {
            FindEmail => new[]
            {
                "{full_name}",
                "{job_title}",
                "{company}",
                "{location}",
                "{profile_url}",
                "{company_url}"
            },
            ContactFit => new[]
            {
                "{brief}",
                "{company_intelligence}",
                "{contacts_json}"
            },
            DataIntegrity => new[]
            {
                "{duplicate_flags}",
                "{contacts_json}"
            },
            LiveContact => new[]
            {
                "{contacts_json}"
            },
            DataEnhancement => new[]
            {
                "{target_fields}",
                "{user_instructions}",
                "{contacts_json}"
            },
            // A query template, filled once per subject - so the contact's own
            // fields, not the batch's JSON. {company} and {domain} are the two
            // that are always filled on the Organisation scope; the per-person
            // ones are empty there, and an operator left without a value is
            // dropped rather than searched for.
            DeepSeekSearch => new[]
            {
                "{company}",
                "{domain}",
                "{website}",
                "{name}",
                "{title}",
                "{location}",
                "{linkedin}",
                "{attribute}",
                "{question}",
                "{today_date}",
                "{year}",
                "{last_year}"
            },
            Insight => new[]
            {
                "{today_date}",
                "{target_fields}",
                "{user_instructions}",
                "{contacts_json}",
                "{web_searched_data}"
            },
            _ => Array.Empty<string>()
        };
    }
}
