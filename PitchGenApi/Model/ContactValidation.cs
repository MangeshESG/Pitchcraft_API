using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PitchGenApi.Model
{
    /// <summary>
    /// The current validation state of one contact: the latest score, comments
    /// and check date for each of the four Audience Assurance checks.
    ///
    /// One wide row per contact rather than one row per check, because the
    /// contact list grid needs all four scores in a single left join — the
    /// hottest query in the product. A row-per-check table would force a pivot
    /// there for no gain, since only the latest result of each check is ever
    /// shown. The per-run history lives in contact_validation_jobs instead.
    ///
    /// A check that has never run leaves its own columns null and does not
    /// touch the others: the checks are independent and one score must never
    /// be derived from another.
    /// </summary>
    [Table("contact_validations")]
    public class ContactValidation
    {
        [Column("insights_confidence")]
        public int? InsightsConfidence { get; set; }

        [Column("insights_comments")]
        public string? InsightsComments { get; set; }

        [Column("insights_checked_at")]
        public DateTime? InsightsCheckedAt { get; set; }

        [Column("insights_result_json")]
        public string? InsightsResultJson { get; set; }

        [Key]
        [Column("id")]
        public int Id { get; set; }

        [Column("client_id")]
        public int ClientId { get; set; }

        [Column("contact_id")]
        public int ContactId { get; set; }

        // ---------------- Contact fit ----------------

        [Column("contact_fit_confidence")]
        public int? ContactFitConfidence { get; set; }

        [Column("contact_fit_comments")]
        public string? ContactFitComments { get; set; }

        /// <summary>Which brief produced the score — a score means nothing without it.</summary>
        [Column("contact_fit_brief_id")]
        public int? ContactFitBriefId { get; set; }

        [Column("contact_fit_checked_at")]
        public DateTime? ContactFitCheckedAt { get; set; }

        [Column("contact_fit_suggestions")]
        public string? ContactFitSuggestionsJson { get; set; }

        /// <summary>
        /// Whether this company belongs in the audience the brief describes,
        /// as one of <see cref="ValidationVerdicts"/>.
        ///
        /// A column of its own rather than something to read back out of the
        /// comments, for the reason the suggestions column gives: parsing a
        /// verdict out of an English sentence is how a reworded prompt
        /// silently flips an answer. The score still carries how sure the
        /// model is; this carries which half of the question it answered.
        /// </summary>
        [Column("contact_fit_company_verdict")]
        [MaxLength(20)]
        public string? ContactFitCompanyVerdict { get; set; }

        /// <summary>Whether this job title belongs in the audience the brief describes.</summary>
        [Column("contact_fit_role_verdict")]
        [MaxLength(20)]
        public string? ContactFitRoleVerdict { get; set; }

        // ---------------- Data integrity ----------------

        [Column("data_integrity_confidence")]
        public int? DataIntegrityConfidence { get; set; }

        /// <summary>
        /// Problems only. The spec is explicit that this must never say "all
        /// fields are complete" or "no duplicates found" — a clean record
        /// returns an empty string and lets the score carry the meaning.
        /// </summary>
        [Column("data_integrity_comments")]
        public string? DataIntegrityComments { get; set; }

        [Column("data_integrity_checked_at")]
        public DateTime? DataIntegrityCheckedAt { get; set; }

        /// <summary>
        /// The corrections this check offered, as
        /// [{"id","field","current","suggested","reason","status","resolvedAt","resolvedBy"}].
        ///
        /// The comments say what is wrong in prose; this says what the value
        /// should be, in a shape a button can act on. They are kept apart
        /// deliberately — parsing a fix back out of an English sentence is how
        /// a typo in the prompt becomes a wrong write to the contact record.
        ///
        /// A re-run replaces the whole list. Accepting one is not a reason to
        /// keep it: the next run judges the corrected record and has nothing
        /// left to say about it.
        /// </summary>
        [Column("data_integrity_suggestions")]
        public string? DataIntegritySuggestionsJson { get; set; }

        // ---------------- Live contact ----------------

        [Column("live_contact_confidence")]
        public int? LiveContactConfidence { get; set; }

        [Column("live_contact_comments")]
        public string? LiveContactComments { get; set; }

        [Column("live_contact_checked_at")]
        public DateTime? LiveContactCheckedAt { get; set; }

        [Column("live_contact_suggestions")]
        public string? LiveContactSuggestionsJson { get; set; }

        /// <summary>
        /// Whether the person is still at that company, as one of
        /// <see cref="ValidationVerdicts"/>.
        ///
        /// Kept apart from the title verdict because the two come apart in the
        /// most common case there is: a promotion leaves the company right and
        /// the title wrong, and one combined answer would have to call that
        /// either a pass or a fail when the useful thing to say is which half
        /// moved.
        /// </summary>
        [Column("live_contact_company_verdict")]
        [MaxLength(20)]
        public string? LiveContactCompanyVerdict { get; set; }

        /// <summary>Whether the person still holds that job title there.</summary>
        [Column("live_contact_title_verdict")]
        [MaxLength(20)]
        public string? LiveContactTitleVerdict { get; set; }

        // ---------------- Email discovery and verification ----------------

        [Column("email_validity_confidence")]
        public int? EmailValidityConfidence { get; set; }

        /// <summary>Provider status verbatim, e.g. Prospeo's "VERIFIED" or Hunter's "risky".</summary>
        [Column("email_validity_status")]
        [MaxLength(50)]
        public string? EmailValidityStatus { get; set; }

        /// <summary>prospeo | hunter | none — which stage of the cascade answered.</summary>
        [Column("email_validity_source")]
        [MaxLength(30)]
        public string? EmailValiditySource { get; set; }

        [Column("email_validity_comments")]
        public string? EmailValidityComments { get; set; }

        [Column("email_checked_at")]
        public DateTime? EmailCheckedAt { get; set; }

        /// <summary>
        /// Not written by a model. This check runs on Prospeo and Hunter, so a
        /// correction here is the address a provider actually returned, offered
        /// when it differs from the one on file.
        /// </summary>
        [Column("email_validity_suggestions")]
        public string? EmailValiditySuggestionsJson { get; set; }

        // ---------------- Customisable data enhancement ----------------

        /// <summary>
        /// How much of what the run was asked for it could establish for this
        /// contact, and how well: 100 means every requested column was filled
        /// or confirmed from solid evidence, a low score means most of it could
        /// not be found.
        ///
        /// Deliberately not a judgement of the record, which is what the other
        /// four scores are. Nothing is written to the contact by a run, so this
        /// number does not say the data is good - it says how much the run had
        /// to offer, which is what decides whether a contact is worth opening.
        /// </summary>
        [Column("data_enhancement_confidence")]
        public int? DataEnhancementConfidence { get; set; }

        /// <summary>
        /// What the run could not establish, and why. Like the data integrity
        /// comments this carries the problems only: a run that filled
        /// everything it was asked for leaves an empty string and lets the
        /// proposals speak for themselves.
        /// </summary>
        [Column("data_enhancement_comments")]
        public string? DataEnhancementComments { get; set; }

        [Column("data_enhancement_checked_at")]
        public DateTime? DataEnhancementCheckedAt { get; set; }

        /// <summary>
        /// The values the run proposed, in the same shape as every other
        /// check's corrections - except that a field here may name a custom
        /// attribute (<c>custom:17</c>) as well as a contact column, and the
        /// "current" side is routinely empty, because filling a blank column is
        /// the point of this check rather than an edge case.
        ///
        /// Each one also carries the column's label as it stood when the run
        /// finished, so the grid can name a custom attribute without having to
        /// load the client's field definitions to render a cell.
        /// </summary>
        [Column("data_enhancement_suggestions")]
        public string? DataEnhancementSuggestionsJson { get; set; }

        /// <summary>
        /// Whether the run that produced those suggestions was told to keep a
        /// copy of whatever it replaces.
        ///
        /// Stamped here by the worker rather than looked up from the job at
        /// accept time, because the suggestions on this row are the only thing
        /// the accept endpoint is given: finding "the job that produced these"
        /// afterwards would mean guessing from timestamps, and would get the
        /// wrong answer for a contact that was in two runs.
        ///
        /// Null means a run from before this shipped, which is read as true -
        /// the safe direction, since the cost of an unwanted copy is a hidden
        /// column and the cost of a missing one is the value itself.
        /// </summary>
        [Column("data_enhancement_preserve_originals")]
        public bool? DataEnhancementPreserveOriginals { get; set; }

        // ---------------- Shared ----------------

        /// <summary>
        /// Merged evidence across checks, as [{"label","url"}]. Kept as one list
        /// rather than per check because the same team page routinely supports
        /// both the fit and the live-contact verdict, and the UI shows one
        /// source list per contact.
        /// </summary>
        [Column("sources_json")]
        public string? SourcesJson { get; set; }

        /// <summary>
        /// Set by hand from "Mark as verified" — the user has checked this
        /// contact themselves, or corrected it after the AI got it wrong.
        ///
        /// Setting it also writes 100 into every confidence column that already
        /// holds a score: a person who has checked the record outranks the
        /// model, and the score column is what the grid sorts, filters and
        /// exports on. Columns for checks that never ran stay null.
        ///
        /// A later run never clears the flag, but it does write its own fresh
        /// score over the 100 — the run is new evidence, and the mark and its
        /// date stay beside it to say a person had looked.
        /// </summary>
        [Column("is_verified")]
        public bool IsVerified { get; set; }

        [Column("verified_at")]
        public DateTime? VerifiedAt { get; set; }

        [Column("verified_by")]
        [MaxLength(200)]
        public string? VerifiedBy { get; set; }

        /// <summary>
        /// Which checks currently hold a 100 that a person typed rather than a
        /// run produced, as {"check_type":{"at","by"}} — written by the bulk
        /// update panel's verify action, by the single-score override beside a
        /// cell, and by "Mark as verified" for each check it raises.
        ///
        /// It exists so the grid can say so. A hand-set 100 and an earned 100
        /// are the same number in the same column, and a user reading a perfect
        /// score deserves to know which of the two they are looking at before
        /// they mail the contact. Sorting, filtering and export all stay on the
        /// score itself: the mark explains the number, it does not qualify it.
        ///
        /// Read and written through <see cref="ManualScoreMarks"/>, which also
        /// clears a check's mark when that check runs again.
        /// </summary>
        [Column("manual_scores_json")]
        public string? ManualScoresJson { get; set; }

        /// <summary>
        /// The corrections column belonging to one check.
        ///
        /// Four columns rather than one shared blob because each check replaces
        /// its own corrections wholesale when it re-runs, and a shared blob
        /// would make every run a read-modify-write that has to be careful not
        /// to wipe the other three. Reading them through here is what keeps
        /// that choice from spreading a four-way switch across the service, the
        /// controller and the grid projection.
        /// </summary>
        public string? SuggestionsJsonFor(string checkType) =>
            ValidationCheckTypes.Normalize(checkType) switch
            {
                ValidationCheckTypes.ContactFit => ContactFitSuggestionsJson,
                ValidationCheckTypes.DataIntegrity => DataIntegritySuggestionsJson,
                ValidationCheckTypes.LiveContact => LiveContactSuggestionsJson,
                ValidationCheckTypes.EmailVerification => EmailValiditySuggestionsJson,
                ValidationCheckTypes.DataEnhancement => DataEnhancementSuggestionsJson,
                _ => null
            };

        /// <summary>
        /// The confidence column belonging to one check.
        ///
        /// Four columns, one per check, are what the grid sorts and filters on,
        /// so they stay columns rather than rows — but anything that acts on
        /// "whichever check the caller named" needs them addressable by key as
        /// well, and that switch is written once here instead of in every
        /// endpoint that takes a check type.
        /// </summary>
        public int? ConfidenceFor(string checkType) =>
            ValidationCheckTypes.Normalize(checkType) switch
            {
                ValidationCheckTypes.ContactFit => ContactFitConfidence,
                ValidationCheckTypes.DataIntegrity => DataIntegrityConfidence,
                ValidationCheckTypes.LiveContact => LiveContactConfidence,
                ValidationCheckTypes.EmailVerification => EmailValidityConfidence,
                ValidationCheckTypes.DataEnhancement => DataEnhancementConfidence,
                _ => null
            };

        public void SetConfidence(string checkType, int? score)
        {
            switch (ValidationCheckTypes.Normalize(checkType))
            {
                case ValidationCheckTypes.ContactFit:
                    ContactFitConfidence = score;
                    break;
                case ValidationCheckTypes.DataIntegrity:
                    DataIntegrityConfidence = score;
                    break;
                case ValidationCheckTypes.LiveContact:
                    LiveContactConfidence = score;
                    break;
                case ValidationCheckTypes.EmailVerification:
                    EmailValidityConfidence = score;
                    break;
                case ValidationCheckTypes.DataEnhancement:
                    DataEnhancementConfidence = score;
                    break;
            }
        }

        public void SetSuggestionsJson(string checkType, string? json)
        {
            switch (ValidationCheckTypes.Normalize(checkType))
            {
                case ValidationCheckTypes.ContactFit:
                    ContactFitSuggestionsJson = json;
                    break;
                case ValidationCheckTypes.DataIntegrity:
                    DataIntegritySuggestionsJson = json;
                    break;
                case ValidationCheckTypes.LiveContact:
                    LiveContactSuggestionsJson = json;
                    break;
                case ValidationCheckTypes.EmailVerification:
                    EmailValiditySuggestionsJson = json;
                    break;
                case ValidationCheckTypes.DataEnhancement:
                    DataEnhancementSuggestionsJson = json;
                    break;
            }
        }

        [Column("created_at")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [Column("updated_at")]
        public DateTime? UpdatedAt { get; set; }
    }
}
