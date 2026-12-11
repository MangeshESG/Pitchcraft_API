namespace PitchGenApi.Model
{
    /// <summary>
    /// What one stage of an email run has done so far.
    ///
    /// Counted from the stage trail each contact comes back with, so these are
    /// outcomes the run actually had rather than an estimate from the totals: a
    /// contact that never reached stage 3 is absent from stage 3's figures
    /// instead of counted as a miss there.
    /// </summary>
    public sealed class EmailStageProgress
    {
        /// <summary>A key from <see cref="EmailEnrichmentStages"/>.</summary>
        public string Stage { get; set; } = "";

        /// <summary>In a flow run, the box this row counts. Null for a list run.</summary>
        public string? Node { get; set; }

        /// <summary>Contacts this stage was actually asked about.</summary>
        public int Checked { get; set; }

        /// <summary>Contacts it produced an address for.</summary>
        public int Found { get; set; }

        /// <summary>
        /// Contacts it had nothing for, which therefore went on to the stage
        /// behind it. On the last stage there is nowhere to pass them to, so
        /// the panel reads this as "no email found" instead.
        /// </summary>
        public int PassedOn { get; set; }

        /// <summary>
        /// Contacts sitting in this stage right now — asked, not yet answered.
        /// A live figure rather than a running total: it goes down as well as
        /// up, and it is zero once the run ends.
        /// </summary>
        public int InProgress { get; set; }
    }

    /// <summary>
    /// The whole of an email run's progress: the per-stage pipeline, plus the
    /// four outcomes the run is judged on.
    ///
    /// Held as one JSON document on the job rather than as columns, because
    /// the stage list is open-ended — a fifth source would otherwise be three
    /// more columns and a migration.
    /// </summary>
    public sealed class EmailRunProgress
    {
        public List<EmailStageProgress> Stages { get; set; } = new();

        /// <summary>
        /// A flow run's tally for one box. Kept apart from the per-stage rows
        /// above because one stage can be several boxes.
        /// </summary>
        public EmailStageProgress ForNode(string node, string stage)
        {
            var existing = Stages.FirstOrDefault(s => s.Node == node);

            if (existing != null)
                return existing;

            var added = new EmailStageProgress { Stage = stage, Node = node };
            Stages.Add(added);
            return added;
        }

        /// <summary>An address for a contact that had none.</summary>
        public int NewEmails { get; set; }

        /// <summary>A different address for a contact that already had one.</summary>
        public int UpdatedEmails { get; set; }

        /// <summary>The address already on the record, found again.</summary>
        public int ConfirmedEmails { get; set; }

        /// <summary>Every stage was asked and none had an address.</summary>
        public int NotFound { get; set; }

        /// <summary>
        /// Contacts dispatched to the search and not yet back, across all
        /// stages. Persisted because the panel reads the row, not the worker's
        /// memory — without it a busy run looks like a stalled one.
        /// </summary>
        public int InProgress { get; set; }

        /// <summary>The stage's running tally, created on first sight.</summary>
        public EmailStageProgress For(string stage)
        {
            var existing = Stages.FirstOrDefault(s => s.Stage == stage && s.Node == null);

            if (existing != null)
                return existing;

            var added = new EmailStageProgress { Stage = stage };
            Stages.Add(added);
            return added;
        }
    }
}
