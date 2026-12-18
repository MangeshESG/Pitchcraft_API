namespace PitchGenApi.Interfaces
{
    using PitchGenApi.Model.DTOs;

    /// <summary>
    /// ZeroBounce email validation (https://www.zerobounce.net), asked whether
    /// one address is real and deliverable.
    ///
    /// The odd one out among the email services: Prospeo, the AI search and
    /// Hunter are all asked to <em>find</em> an address, and this one is asked
    /// to <em>judge</em> one. It can therefore never be the stage that produces
    /// an answer, only the stage that qualifies it — which is why the email
    /// verification stage sits last in the default pipeline.
    /// </summary>
    public interface IZeroBounceEmailService
    {
        /// <summary>False when no ZeroBounce key is stored in supplier accounts; the stage is then skipped.</summary>
        bool IsConfigured { get; }

        /// <summary>
        /// Verifies one address. Never throws: a bad key, a transport failure,
        /// an error payload and "we could not decide" all come back as a
        /// <see cref="ZeroBounceLookupResult"/>, because the caller is one
        /// stage of a pipeline and a verification that could not run must not
        /// cost the run the address it had already paid to find.
        /// </summary>
        /// <param name="email">The address to verify.</param>
        /// <param name="signupIp">
        /// The IP the address signed up from, when the record has one.
        /// ZeroBounce returns the country, region, city and zipcode of this IP
        /// and nothing else changes, so it is optional everywhere.
        /// </param>
        Task<ZeroBounceLookupResult> VerifyAsync(
            string email,
            string? signupIp = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// How many ZeroBounce credits the account has left, or null when the
        /// call could not be made. -1 from the API means the key is invalid and
        /// is returned as it comes, because that is the only signal ZeroBounce
        /// gives for it.
        /// </summary>
        Task<int?> GetCreditBalanceAsync(CancellationToken cancellationToken = default);
    }
}
