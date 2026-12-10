using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PitchGenApi.Model
{
    /// <summary>
    /// One validation run, and what it actually cost.
    ///
    /// The cost columns are the point of this table. Web search dominates the
    /// price of a run, not as a separate fee but through the tokens it burns:
    /// the searching, the reasoning between searches and the running commentary
    /// are all billed as model output, and how many searches a batch needs
    /// cannot be predicted, only measured. Every run therefore records its real
    /// token usage and its real search count so cost per 100 contacts can be
    /// derived from production data before credit pricing is set.
    /// </summary>
    [Table("contact_validation_jobs")]
    public class ContactValidationJob
    {
        [Key]
        [Column("id")]
        public int Id { get; set; }

        [Column("client_id")]
        public int ClientId { get; set; }

        /// <summary>One of <see cref="ValidationCheckTypes"/>.</summary>
        [Column("check_type")]
        [MaxLength(50)]
        public string CheckType { get; set; } = "";

        /// <summary>The brief scored against; only ever set for contact fit.</summary>
        [Column("brief_id")]
        public int? BriefId { get; set; }

        /// <summary>
        /// The columns a Customisable Data Enhancement run was pointed at, as
        /// a JSON array of canonical keys - <c>["job_title","custom:17"]</c>.
        /// Null for every other check.
        ///
        /// Stored on the job rather than held in memory because the run is
        /// queued: the process that builds the prompt is not the one that took
        /// the request, and may not even be the same machine. It is also what
        /// the run log reads to say what a past run was asked to do.
        /// </summary>
        [Column("target_fields")]
        public string? TargetFieldsJson { get; set; }

        /// <summary>
        /// Which email search stages this run uses, and in which order, as a
        /// JSON array of keys from <see cref="EmailEnrichmentStages"/>. Null
        /// for every other check, and null on an email run queued before
        /// presets existed — which reads as every stage in its default order,
        /// the behaviour those runs had.
        ///
        /// The order is part of the data, not a presentation detail: a preset
        /// may run Hunter before the AI search, or verification first, and the
        /// run has to be able to say which it did.
        ///
        /// Copied onto the job rather than referenced by preset id: editing a
        /// preset must not change what a run that is already going is doing,
        /// and the run log has to be able to say what a past run actually ran.
        ///
        /// Added by hand in SSMS:
        ///   ALTER TABLE dbo.contact_validation_jobs
        ///       ADD stages_json         NVARCHAR(400) NULL,
        ///           stage_progress_json NVARCHAR(MAX) NULL;
        /// </summary>
        [Column("stages_json")]
        [MaxLength(400)]
        public string? StagesJson { get; set; }

        /// <summary>
        /// The preset's branching flow, copied onto the run for the same
        /// reason as <see cref="StagesJson"/>. Null for a list preset and for
        /// every other check.
        ///
        /// Added by hand in SSMS:
        ///   ALTER TABLE dbo.contact_validation_jobs ADD flow_json NVARCHAR(MAX) NULL;
        /// </summary>
        [Column("flow_json")]
        public string? FlowJson { get; set; }

        /// <summary>
        /// What each stage of an email run has done so far — how many contacts
        /// reached it, how many it found an address for, how many it passed on
        /// — as the JSON of <see cref="EmailStageProgress"/>.
        ///
        /// Written as the run goes, on the saves it was already making, so the
        /// panel can show the pipeline filling up rather than only a total.
        /// </summary>
        [Column("stage_progress_json")]
        public string? StageProgressJson { get; set; }

        /// <summary>
        /// The flow this run follows, or null when it runs its stage list.
        /// </summary>
        [NotMapped]
        public EmailEnrichmentFlow? Flow
        {
            get => EmailEnrichmentFlows.Parse(FlowJson);
            set => FlowJson = value == null ? null : EmailEnrichmentFlows.Serialize(value);
        }

        /// <summary>
        /// The stages this run should use, in the order it should use them:
        /// what was saved, or every stage in its default order when nothing
        /// was.
        /// </summary>
        [NotMapped]
        public List<string> Stages
        {
            get
            {
                if (string.IsNullOrWhiteSpace(StagesJson))
                    return EmailEnrichmentStages.InOrder.ToList();

                try
                {
                    return EmailEnrichmentStages.Normalize(
                        System.Text.Json.JsonSerializer.Deserialize<List<string>>(StagesJson));
                }
                catch (System.Text.Json.JsonException)
                {
                    return EmailEnrichmentStages.InOrder.ToList();
                }
            }
            set => StagesJson = System.Text.Json.JsonSerializer.Serialize(
                EmailEnrichmentStages.Normalize(value));
        }

        /// <summary>
        /// What the user typed into the run panel, verbatim. The standing half
        /// of the instruction is the admin-editable prompt; this is the half
        /// that is specific to the run, and the two are kept apart so a user's
        /// sentence can never silently replace the rules the prompt sets.
        /// </summary>
        [Column("instructions")]
        public string? Instructions { get; set; }

        /// <summary>
        /// Whether accepting one of this run's suggestions should first keep a
        /// copy of the value it replaces, in contact_original_values.
        ///
        /// Carried on the job because the two halves of the decision happen in
        /// different requests, days apart: the box is ticked when the run is
        /// queued, and the copy can only be taken when someone clicks Accept.
        /// The worker stamps it onto each contact's validation row as it
        /// records the results, which is what the accept endpoint reads.
        ///
        /// Defaults to true, here and in the column default, so a run queued
        /// before this shipped - and any caller that does not send the field -
        /// keeps originals rather than silently discarding them.
        /// </summary>
        [Column("preserve_originals")]
        public bool PreserveOriginals { get; set; } = true;

        [Column("model_name")]
        [MaxLength(200)]
        public string? ModelName { get; set; }

        /// <summary>openai | deepseek | prospeo — which backend actually ran it.</summary>
        [Column("provider")]
        [MaxLength(50)]
        public string? Provider { get; set; }

        /// <summary>One of <see cref="ValidationJobStatuses"/>.</summary>
        [Column("status")]
        [MaxLength(20)]
        public string Status { get; set; } = ValidationJobStatuses.Queued;

        [Column("contact_count")]
        public int ContactCount { get; set; }

        [Column("processed_count")]
        public int ProcessedCount { get; set; }

        [Column("failed_count")]
        public int FailedCount { get; set; }

        [Column("input_tokens")]
        public int InputTokens { get; set; }

        /// <summary>
        /// Cached prompt tokens, billed at a small fraction of the miss rate.
        /// Reported separately because a batch that reuses one brief across
        /// many chunks should show most of its input as cache hits — if it
        /// doesn't, the prompt assembly is wrong.
        /// </summary>
        [Column("cached_tokens")]
        public int CachedTokens { get; set; }

        [Column("output_tokens")]
        public int OutputTokens { get; set; }

        [Column("total_tokens")]
        public int TotalTokens { get; set; }

        /// <summary>
        /// Actual server-side web searches performed, counted from the
        /// provider's tool trace. Cost scales with this, not with contacts.
        /// </summary>
        [Column("web_search_calls")]
        public int WebSearchCalls { get; set; }

        /// <summary>
        /// Token cost priced from ModelRates. Search is not added separately:
        /// both providers bill server-side search as the extra model tokens it
        /// consumes, and those tokens are already counted here.
        /// </summary>
        [Column("calculated_cost")]
        public decimal CalculatedCost { get; set; }

        [Column("credits_charged")]
        public int CreditsCharged { get; set; }

        [Column("elapsed_ms")]
        public int ElapsedMs { get; set; }

        [Column("error_message")]
        public string? ErrorMessage { get; set; }

        [Column("created_at")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [Column("started_at")]
        public DateTime? StartedAt { get; set; }

        [Column("completed_at")]
        public DateTime? CompletedAt { get; set; }

        [Column("created_by")]
        [MaxLength(200)]
        public string? CreatedBy { get; set; }

        /// <summary>
        /// Which process claimed the run, as machine:pid. Diagnostic only — the
        /// claim itself is enforced by the atomic status flip, not by this — but
        /// when a job goes stale this is the only record of where it went.
        /// </summary>
        [Column("owner")]
        [MaxLength(100)]
        public string? Owner { get; set; }

        /// <summary>
        /// Touched every time the run saves a batch. A running job whose
        /// heartbeat has stopped is a job whose process died: nothing else can
        /// tell the difference between that and a slow provider, and without it
        /// an abandoned run stays "running" forever and its credits are never
        /// returned.
        /// </summary>
        [Column("heartbeat_at")]
        public DateTime? HeartbeatAt { get; set; }

        /// <summary>
        /// How many times a runner has claimed this job. Incremented by the
        /// claim, so a run that keeps killing its process is eventually failed
        /// and refunded rather than requeued forever.
        /// </summary>
        [Column("attempts")]
        public int Attempts { get; set; }
    }

    /// <summary>
    /// One contact inside a run. Exists so a partly-failed job can be reported
    /// honestly and refunded in proportion: a model that skips 12 of 50
    /// contacts should not be charged for them.
    /// </summary>
    [Table("contact_validation_job_items")]
    public class ContactValidationJobItem
    {
        [Key]
        [Column("id")]
        public int Id { get; set; }

        [Column("job_id")]
        public int JobId { get; set; }

        [Column("contact_id")]
        public int ContactId { get; set; }

        /// <summary>One of <see cref="ValidationItemStatuses"/>.</summary>
        [Column("status")]
        [MaxLength(20)]
        public string Status { get; set; } = ValidationItemStatuses.Pending;

        [Column("error")]
        public string? Error { get; set; }
    }
}
