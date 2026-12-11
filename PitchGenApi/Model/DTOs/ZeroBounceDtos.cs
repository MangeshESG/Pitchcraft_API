using System.Text.Json.Serialization;

namespace PitchGenApi.Model.DTOs
{
    /// <summary>
    /// How an address came out of verification, reduced to the four answers
    /// anything downstream actually acts on.
    ///
    /// ZeroBounce returns seven statuses and twenty-odd sub-statuses, which is
    /// the right amount of detail for a trace and far too much for a score or a
    /// badge. The verbatim status and sub-status are kept alongside this, so
    /// nothing is lost — this is the reading of them, not a replacement.
    /// </summary>
    public enum EmailVerificationVerdict
    {
        /// <summary>Never asked, or asked and it could not answer at all.</summary>
        NotChecked,

        /// <summary>Safe to email: ZeroBounce "valid".</summary>
        Deliverable,

        /// <summary>
        /// Might deliver, might not, and might cost you reputation if it does:
        /// catch-all, do_not_mail, abuse.
        /// </summary>
        Risky,

        /// <summary>Do not send: invalid, spamtrap.</summary>
        Undeliverable,

        /// <summary>
        /// ZeroBounce answered but could not decide — a slow or defensive mail
        /// server. Charged nothing by ZeroBounce, and worth re-running.
        /// </summary>
        Unknown
    }

    /// <summary>
    /// One ZeroBounce v2 /validate call, in the shape the email search's
    /// verification stage reads.
    ///
    /// Carries the raw exchange so a surprising verdict can be explained from
    /// the admin trace without spending another ZeroBounce credit to reproduce
    /// it — the same bargain <see cref="ProspeoLookupResult"/> makes.
    /// </summary>
    public sealed class ZeroBounceLookupResult
    {
        public bool ApiKeyConfigured { get; set; }

        public string Endpoint { get; set; } = "";

        /// <summary>The request URL with the API key removed, for the admin trace.</summary>
        public string? RequestUrl { get; set; }

        public int? HttpStatus { get; set; }

        /// <summary>The verbatim ZeroBounce response body.</summary>
        public string? RawResponse { get; set; }

        /// <summary>The address that was verified.</summary>
        public string? Address { get; set; }

        /// <summary>ZeroBounce's own status: valid, invalid, catch-all, unknown, spamtrap, abuse, do_not_mail.</summary>
        public string? Status { get; set; }

        /// <summary>ZeroBounce's sub-status, e.g. mailbox_not_found, role_based, greylisted. Often empty.</summary>
        public string? SubStatus { get; set; }

        public bool? FreeEmail { get; set; }

        /// <summary>True when the domain accepts mail for any recipient.</summary>
        public bool? CatchAllDomain { get; set; }

        /// <summary>ZeroBounce's suggested correction for a misspelt domain.</summary>
        public string? DidYouMean { get; set; }

        public string? Domain { get; set; }

        /// <summary>Returned as a string by the API, and null for a domain it does not know.</summary>
        public string? DomainAgeDays { get; set; }

        public string? SmtpProvider { get; set; }

        /// <summary>Returned by the API as the string "true"/"false".</summary>
        public bool? MxFound { get; set; }

        public string? MxRecord { get; set; }

        public string? FirstName { get; set; }

        public string? LastName { get; set; }

        public string? Gender { get; set; }

        /// <summary>The UTC time ZeroBounce validated it, as the API formats it.</summary>
        public string? ProcessedAt { get; set; }

        /// <summary>Why this call produced no verdict, when it did not.</summary>
        public string? RejectedBecause { get; set; }

        /// <summary>
        /// Set when the supplier account, not the contact, is why nothing came
        /// back: out of credits, bad key, rate limit, no access, service down.
        /// One of <see cref="PitchGenApi.Model.StageHealthIssues"/>.
        /// </summary>
        public string? HealthIssue { get; set; }

        public int ElapsedMs { get; set; }

        /// <summary>True when ZeroBounce returned a status we recognise.</summary>
        public bool Answered => Verdict != EmailVerificationVerdict.NotChecked;

        /// <summary>
        /// The reading of <see cref="Status"/>.
        ///
        /// An unrecognised status is NotChecked rather than Risky: a status
        /// ZeroBounce adds later must not quietly start marking good addresses
        /// as questionable, and a verdict we cannot interpret is not a verdict.
        /// </summary>
        public EmailVerificationVerdict Verdict => (Status ?? "").Trim().ToLowerInvariant() switch
        {
            "valid" => EmailVerificationVerdict.Deliverable,
            "catch-all" or "catchall" => EmailVerificationVerdict.Risky,
            "do_not_mail" or "abuse" => EmailVerificationVerdict.Risky,
            "invalid" or "spamtrap" => EmailVerificationVerdict.Undeliverable,
            "unknown" => EmailVerificationVerdict.Unknown,
            _ => EmailVerificationVerdict.NotChecked
        };

        /// <summary>
        /// The verdict as a 0-100 confidence, on the same scale the AI search
        /// and Hunter score themselves on, so one column can hold all three.
        ///
        /// Deliberately not 100 for a valid address: ZeroBounce itself puts the
        /// bounce rate on those at under 2%, and a figure of 98 says that
        /// honestly. Null when nothing was verified, which leaves whatever
        /// confidence the finding stage reported standing.
        /// </summary>
        public int? Confidence => (Status ?? "").Trim().ToLowerInvariant() switch
        {
            "valid" => 98,
            "catch-all" or "catchall" => 55,
            "unknown" => 45,
            "do_not_mail" => 25,
            "abuse" => 15,
            "spamtrap" => 5,
            "invalid" => 2,
            _ => null
        };

        /// <summary>
        /// The verdict in a sentence, for the run log and the contact's
        /// comments.
        ///
        /// Names no supplier and quotes no status code. Both were in here
        /// first, and both were the wrong thing to show a customer: "ZeroBounce
        /// returned 'invalid' (mailbox_not_found)" asks them to learn one
        /// vendor's vocabulary to find out that the mailbox does not exist. The
        /// verbatim status and sub-status are still on this object and still go
        /// to the admin trace, where they are what you actually want.
        /// </summary>
        public string Explain()
        {
            if (!Answered)
                return "The address could not be checked.";

            var head = Verdict switch
            {
                EmailVerificationVerdict.Deliverable =>
                    "Email verification: the address is real and deliverable",
                EmailVerificationVerdict.Risky =>
                    "Email verification: the address is risky to send to",
                EmailVerificationVerdict.Undeliverable =>
                    "Email verification: the address is not deliverable",
                _ =>
                    "Email verification: the address could not be confirmed either way"
            };

            var reason = PlainReason();

            return reason == null ? head + "." : head + " — " + reason + ".";
        }

        /// <summary>
        /// The sub-status in words, or null when it adds nothing the verdict
        /// has not already said.
        ///
        /// Every one of these is a documented ZeroBounce sub-status rewritten
        /// as the thing that is actually true about the address, so a customer
        /// reading a contact's comments learns something they can act on. An
        /// unrecognised code falls through to null rather than being printed
        /// raw: a code we have not translated is noise in a comment, and it is
        /// still in the trace for whoever needs it.
        /// </summary>
        private string? PlainReason() => (SubStatus ?? "").Trim().ToLowerInvariant() switch
        {
            // Why it will not arrive.
            "mailbox_not_found" => "the mailbox does not exist",
            "no_dns_entries" => "the domain has no working mail records",
            "failed_syntax_check" => "the address is not a valid email address",
            "possible_typo" => "the domain looks misspelt",
            "does_not_accept_mail" => "the domain does not accept incoming mail",
            "unroutable_ip_address" => "the domain points at an unreachable server",
            "mailbox_quota_exceeded" => "the mailbox is full",

            // Why it is risky even though it may arrive.
            "role_based" => "it is a shared address such as info@ or sales@, not a person",
            "role_based_catch_all" => "it is a shared address on a domain that accepts anything",
            "role_based_accept_all" => "it is a shared address such as info@ or sales@, not a person",
            "disposable" => "it is a temporary address that will stop working",
            "mx_forward" => "the domain forwards all of its mail elsewhere",
            "toxic" => "the address is known for spam or abuse",
            "global_suppression" => "the address is on global do-not-mail lists",
            "possible_trap" => "the address looks like a spam trap",
            "accept_all" => "the domain accepts mail for any address, so the mailbox itself " +
                            "could not be confirmed",
            "alias_address" => "it forwards to another mailbox",
            "alternate" => "it is a secondary address and tends to get less attention",

            // Why no answer was possible.
            "greylisted" => "the mail server asked us to try again later",
            "antispam_system" => "an anti-spam system blocked the check",
            "mail_server_did_not_respond" => "the mail server did not answer",
            "mail_server_temporary_error" => "the mail server reported a temporary problem",
            "failed_smtp_connection" => "the mail server refused the connection",
            "forcible_disconnect" => "the mail server hung up on the check",
            "timeout_exceeded" => "the mail server was too slow to answer",
            "exception_occurred" => "the check could not be completed",

            _ => null
        };

        public static ZeroBounceLookupResult Skipped(string reason) =>
            new() { RejectedBecause = reason };
    }

    /// <summary>
    /// The ZeroBounce v2 /validate response.
    ///
    /// Several fields the API documents as booleans or numbers come back as
    /// JSON strings ("true", "3431"), and <c>domain_age_days</c> has been seen
    /// as both. They are all read as strings here and converted once, in the
    /// service, rather than risking a deserialisation exception on a field
    /// nobody is deciding anything on.
    /// </summary>
    public sealed class ZeroBounceValidateResponseDto
    {
        [JsonPropertyName("address")]
        public string? Address { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("sub_status")]
        public string? SubStatus { get; set; }

        [JsonPropertyName("free_email")]
        public JsonFlexibleBool FreeEmail { get; set; }

        [JsonPropertyName("catchall_domain")]
        public JsonFlexibleBool CatchAllDomain { get; set; }

        [JsonPropertyName("did_you_mean")]
        public string? DidYouMean { get; set; }

        [JsonPropertyName("account")]
        public string? Account { get; set; }

        [JsonPropertyName("domain")]
        public string? Domain { get; set; }

        [JsonPropertyName("domain_age_days")]
        public JsonFlexibleString DomainAgeDays { get; set; }

        [JsonPropertyName("smtp_provider")]
        public string? SmtpProvider { get; set; }

        [JsonPropertyName("mx_found")]
        public JsonFlexibleBool MxFound { get; set; }

        [JsonPropertyName("mx_record")]
        public string? MxRecord { get; set; }

        [JsonPropertyName("firstname")]
        public string? FirstName { get; set; }

        [JsonPropertyName("lastname")]
        public string? LastName { get; set; }

        [JsonPropertyName("gender")]
        public string? Gender { get; set; }

        [JsonPropertyName("processed_at")]
        public string? ProcessedAt { get; set; }

        /// <summary>
        /// Set instead of everything above when the key is wrong or the account
        /// is out of credits — ZeroBounce answers 200 with {"error": "..."},
        /// so this is the only way to tell that case from a verdict.
        /// </summary>
        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }

    /// <summary>
    /// A boolean that may arrive as true, as "true", or as nothing at all.
    /// </summary>
    [JsonConverter(typeof(JsonFlexibleBoolConverter))]
    public readonly struct JsonFlexibleBool
    {
        public JsonFlexibleBool(bool? value) => Value = value;

        public bool? Value { get; }
    }

    /// <summary>
    /// A value that may arrive as a number or as a string, and is only ever
    /// displayed. Reading it as a string avoids a deserialisation failure on
    /// the whole response over a field nothing branches on.
    /// </summary>
    [JsonConverter(typeof(JsonFlexibleStringConverter))]
    public readonly struct JsonFlexibleString
    {
        public JsonFlexibleString(string? value) => Value = value;

        public string? Value { get; }
    }

    internal sealed class JsonFlexibleBoolConverter
        : System.Text.Json.Serialization.JsonConverter<JsonFlexibleBool>
    {
        public override JsonFlexibleBool Read(
            ref System.Text.Json.Utf8JsonReader reader,
            Type typeToConvert,
            System.Text.Json.JsonSerializerOptions options) =>
            reader.TokenType switch
            {
                System.Text.Json.JsonTokenType.True => new JsonFlexibleBool(true),
                System.Text.Json.JsonTokenType.False => new JsonFlexibleBool(false),
                System.Text.Json.JsonTokenType.String =>
                    new JsonFlexibleBool(bool.TryParse(reader.GetString(), out var parsed) ? parsed : null),
                _ => new JsonFlexibleBool(null)
            };

        public override void Write(
            System.Text.Json.Utf8JsonWriter writer,
            JsonFlexibleBool value,
            System.Text.Json.JsonSerializerOptions options)
        {
            if (value.Value is { } actual)
                writer.WriteBooleanValue(actual);
            else
                writer.WriteNullValue();
        }
    }

    internal sealed class JsonFlexibleStringConverter
        : System.Text.Json.Serialization.JsonConverter<JsonFlexibleString>
    {
        public override JsonFlexibleString Read(
            ref System.Text.Json.Utf8JsonReader reader,
            Type typeToConvert,
            System.Text.Json.JsonSerializerOptions options) =>
            reader.TokenType switch
            {
                System.Text.Json.JsonTokenType.String => new JsonFlexibleString(reader.GetString()),
                System.Text.Json.JsonTokenType.Number =>
                    new JsonFlexibleString(reader.TryGetInt64(out var whole)
                        ? whole.ToString()
                        : reader.GetDouble().ToString()),
                _ => new JsonFlexibleString(null)
            };

        public override void Write(
            System.Text.Json.Utf8JsonWriter writer,
            JsonFlexibleString value,
            System.Text.Json.JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Value);
    }
}
