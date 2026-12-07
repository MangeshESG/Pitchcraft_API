namespace PitchGenApi.Interfaces
{
    using PitchGenApi.Model.DTOs;
    using PitchGenApi.Services;

    /// <summary>
    /// The email unlock, shared by the browser extension and the Audience
    /// Assurance email check. See <see cref="EmailUnlockService"/>.
    /// </summary>
    public interface IEmailUnlockService
    {
        /// <summary>
        /// Runs the stages the request asked for, in the order it asked for
        /// them, stopping once one produces an address it is confident in.
        ///
        /// A request that names no stages runs every stage in its default
        /// order — cache, Prospeo, the AI search, Hunter, then verification —
        /// which is what the extension gets by never naming any.
        /// </summary>
        /// <param name="isAdmin">
        /// Whether the caller may see the trace. It carries the raw prompt and
        /// the raw model reply, so it is attached only when this is true.
        /// </param>
        /// <param name="onStageStart">
        /// Called with a stage key from <see cref="Model.EmailEnrichmentStages"/>
        /// as each stage begins, so a bulk run can say where its contacts
        /// currently are. Optional, and null for the extension, which has one
        /// profile in front of the user and nothing to report progress to.
        /// </param>
        Task<UnlockEmailResult> UnlockAsync(
            ProspeoUnlockRequestDto request,
            bool isAdmin,
            CancellationToken cancellationToken,
            Action<string>? onStageStart = null);

        /// <summary>The AI search stage on its own, for the extension's find-email endpoint.</summary>
        Task<AiEmailSearchOutcome> FindEmailWithAiCoreAsync(
            FindEmailAiRequestDto request,
            int billingClientId);
    }
}
