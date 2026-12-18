using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using PitchGenApi.Database;
using PitchGenApi.Helpers;
using PitchGenApi.Interfaces;
using PitchGenApi.Model;
using PitchGenApi.Model.DTOs;
using PitchGenApi.Repositories;
using PitchGenApi.Services;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using UglyToad.PdfPig.Graphics.Operations.PathPainting;

namespace PitchGenApi.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class LoginController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly IUserRepository _userRepository;
        private readonly JwtService _jwtService;
        private readonly AuthSessionService _sessions;
        private readonly IResetPassworde _resetPassword;
        private readonly IStripeRepository _stripe;
        private readonly IRegisterEmailSender _register;
        private readonly ICompanyAlertService _companyAlert;
        private readonly DefaultCustomFieldSeeder _defaultCustomFieldSeeder;
        private readonly ISecuritySettingsService _securitySettings;
        private readonly ISuperAdminGuard _superAdminGuard;
        private readonly IConfiguration _configuration;
        private readonly IHttpClientFactory _httpClientFactory;



        public LoginController(AppDbContext context, IStripeRepository stripe, IUserRepository userRepository, JwtService jwtService, AuthSessionService sessions, IResetPassworde resetPassword, IRegisterEmailSender register, ICompanyAlertService companyAlert, DefaultCustomFieldSeeder defaultCustomFieldSeeder, ISecuritySettingsService securitySettings, ISuperAdminGuard superAdminGuard, IConfiguration configuration, IHttpClientFactory httpClientFactory)
        {
            _context = context;
            _userRepository = userRepository;
            _jwtService = jwtService;
            _sessions = sessions;
            _resetPassword = resetPassword;
            _stripe = stripe;
            _register = register;
            _companyAlert = companyAlert;
            _defaultCustomFieldSeeder = defaultCustomFieldSeeder;
            _securitySettings = securitySettings;
            _superAdminGuard = superAdminGuard;
            _configuration = configuration;
            _httpClientFactory = httpClientFactory;
        }

        private async Task<bool> IsCaptchaValidAsync(string? token)
        {
            var secret = _configuration["Recaptcha:SecretKey"];
            if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(token)) return false;

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var response = await _httpClientFactory.CreateClient().PostAsync(
                    "https://www.google.com/recaptcha/api/siteverify",
                    new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["secret"] = secret,
                        ["response"] = token
                    }), timeout.Token);
                if (!response.IsSuccessStatusCode) return false;

                var result = JsonConvert.DeserializeObject<RecaptchaResult>(
                    await response.Content.ReadAsStringAsync());
                return result?.Success == true;
            }
            catch (HttpRequestException)
            {
                return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        private sealed class RecaptchaResult
        {
            [JsonProperty("success")]
            public bool Success { get; set; }
        }

        private bool IsAllowedExtensionLogin()
        {
            var extensionId = Request.Headers["X-Pitchkraft-Extension-Id"].ToString();
            if (extensionId.Length != 32 || extensionId.Any(character => character < 'a' || character > 'p'))
                return false;

            if (!string.Equals(Request.Headers["Origin"].ToString(),
                    $"chrome-extension://{extensionId}", StringComparison.Ordinal))
                return false;

            return string.Equals(extensionId, "ikelaephojkjglbknldgiopbpdaklkbl",
                StringComparison.Ordinal);
        }

        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] LoginRequestDTO dto)
        {
            if (dto == null || (!IsAllowedExtensionLogin() && !await IsCaptchaValidAsync(dto.CaptchaToken)))
            {
                return BadRequest(new { Message = "Please complete the I’m not a robot check and try again." });
            }

            try
            {
                Console.WriteLine($"Login started for user: {dto?.username}");

                var user = await _userRepository.GetUser(dto.username);

                Console.WriteLine("User fetched successfully");

                var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString();
                var userAgent = Request.Headers["User-Agent"].ToString();
                var browserName = EmailTrackingHelper.GetBrowserName(userAgent);

                if (user == null)
                {
                    return Unauthorized(new { Message = "Email does not exist. Please check your email address." });
                }
                if (user.IsSuspended) return Unauthorized(new { Message = "This account is suspended." });

                if (!VerifyPassword(dto.password, user.PasswordHash))
                {
                    return Unauthorized(new { Message = "Wrong password. Please try again." });
                }

                Console.WriteLine("Password verified");

                if (user.TrustDiviceNumber != null &&
                    user.TrustDiviceNumber == dto.trustednumber &&
                    user.TrustExpiry > DateTime.Now)
                {
                    Console.WriteLine("Trusted device login");

                    var sessionId = await _sessions.CreateAsync(user.Id, dto.KeepSignedIn, Response);

                    var tokenDirect = _jwtService.GeneratenewToken(
                        dto.username,
                        user.Id,
                        user.FirstName?.ToString(),
                        user.LastName?.ToString(), sessionId);

                    return Ok(new
                    {
                        Token = tokenDirect,
                        user.IsAdmin
                    });
                }

                // Settings > Security lets an admin turn device verification off
                // for everyone; then a correct username and password is enough.
                if (!await _securitySettings.IsLoginOtpEnabledAsync())
                {
                    Console.WriteLine("OTP disabled by admin - signing in directly");

                    var sessionId = await _sessions.CreateAsync(user.Id, dto.KeepSignedIn, Response);

                    var tokenNoOtp = _jwtService.GeneratenewToken(
                        dto.username,
                        user.Id,
                        user.FirstName?.ToString(),
                        user.LastName?.ToString(), sessionId);

                    try
                    {
                        await _register.LoginDetect(user, ipAddress, browserName);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("Login alert email failed: " + ex.Message);
                    }

                    return Ok(new
                    {
                        Token = tokenNoOtp,
                        user.IsAdmin
                    });
                }

                Console.WriteLine("OTP flow started");

                string otp = OtpGenerator.GenerateSecureOtp();

                if (user.TrustDiviceNumber == null ||
                    user.TrustDiviceNumber != dto.trustednumber)
                {
                    Console.WriteLine("Sending OTP email");

                    await _register.TrustOtpEmail(
                        user.Email,
                        otp,
                        user.FirstName,
                        ipAddress,
                        browserName);

                    Console.WriteLine("OTP email sent");
                }

                var otpEntity = new EmailOtpVerification
                {
                    Email = user.Email,
                    OTP = otp,
                    username = dto.username,
                    IsVerified = false,
                    OtpType = "login verify",
                    CreatedAt = DateTime.Now,
                    ExpiresAt = DateTime.Now.AddMinutes(10)
                };

                Console.WriteLine("Saving OTP");

                _context.EmailOtpVerifications.Add(otpEntity);
                await _context.SaveChangesAsync();

                Console.WriteLine("OTP saved");

                return Ok(new
                {
                    success = true,
                    message = "OTP sent successfully"
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    Error = ex.Message,
                    InnerException = ex.InnerException?.Message,
                    StackTrace = ex.StackTrace
                });
            }
        }

        private bool VerifyPassword(string password, string storedPasswordHash)
        {
            using (var sha256 = SHA256.Create())
            {
                byte[] inputBytes = Encoding.UTF8.GetBytes(password);
                byte[] hashBytes = sha256.ComputeHash(inputBytes);
                string hashOfInput = Convert.ToBase64String(hashBytes);

                return hashOfInput == storedPasswordHash;
            }
        }

        [HttpPost("verify_trust_otp")]
        public async Task<IActionResult> TrustedDivice([FromQuery] string? username, [FromQuery] string otp, [FromQuery] bool trustthisdivice, [FromQuery] bool keepSignedIn = false)
        {
            var user = await _userRepository.GetUser(username);

            var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString();
            var userAgent = Request.Headers["User-Agent"].ToString();
            var browserName = EmailTrackingHelper.GetBrowserName(userAgent);

            var otpDetails = await _userRepository.GetOtpDetails(otp, username);

            if (string.IsNullOrEmpty(otp) ||
                user == null ||
                otpDetails == null ||
                otpDetails.OTP != otp ||
                otpDetails.ExpiresAt < DateTime.Now ||
                otpDetails.IsVerified)
            {
                return BadRequest("Invalid OTP, try again");
            }


            otpDetails.IsVerified = true;
            _context.SaveChanges();

            if (trustthisdivice)
            {
                int r = RandomNumberGenerator.GetInt32(100000, 1000000);
                DateTime expiry = DateTime.Now.AddDays(30);

                user.TrustDiviceNumber = r;
                user.TrustExpiry = expiry;

                await _userRepository.Update(user);

                //return Ok(new { message = "Device trusted for 30 days", code = r });
            }

            if (user.IsSuspended) return Unauthorized(new { message = "This account is suspended." });
            var sessionId = await _sessions.CreateAsync(user.Id, keepSignedIn, Response);
            var token = _jwtService.GeneratenewToken(user.Username, user.Id, user.FirstName.ToString(), user.LastName.ToString(), sessionId);
            try
            {
                await _register.LoginDetect(user, ipAddress, browserName);
            }
            catch (Exception ex)
            {
                Console.WriteLine("Login alert email failed: " + ex.Message);
            }
            return Ok(new
            {
                user.IsAdmin,
                Token = token,
                trustenumber = user.TrustDiviceNumber,
            });
        }

        // Step 1: Register Request → Generate OTP → Send Email
        [HttpPost("register")]
        public async Task<IActionResult> Register([FromBody] RegisterRequest request)
        {
            if (request == null || !await IsCaptchaValidAsync(request.CaptchaToken))
                return BadRequest("Please complete the CAPTCHA check and try again.");

            // Only registration details are kept while the email OTP is pending.
            request.CaptchaToken = null;

            if (_context.ClientDetails.Any(u => u.Email == request.Email || u.Username == request.Username))
            {
                return BadRequest("Email or Username already exists.");
            }

            // Generate OTP
            string otp = OtpGenerator.GenerateSecureOtp();

            // Save OTP
            var otpEntity = new EmailOtpVerification
            {
                Email = request.Email,
                username = request.Username,
                OTP = otp,
                IsVerified = false,
                CreatedAt = DateTime.Now,
                OtpType = "registration",
                ExpiresAt = DateTime.Now.AddMinutes(10)
            };
            _context.EmailOtpVerifications.Add(otpEntity);

            // Save Registration Details as Temp Data (10 minutes)
            var tempRegister = new TempRegisterData
            {
                Email = request.Email,
                JsonData = JsonConvert.SerializeObject(request),
                CreatedAt = DateTime.Now,
                ExpiresAt = DateTime.Now.AddMinutes(10)
            };
            _context.TempRegisterData.Add(tempRegister);

            _context.SaveChanges();

            // Send OTP Email
            var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString();
            var userAgent = Request.Headers["User-Agent"].ToString();
            var browserName = EmailTrackingHelper.GetBrowserName(userAgent);

            await _register.SendOtpEmail(request.Email, otp, request.FirstName, ipAddress, browserName);

            return Ok("OTP sent to your email.");
        }

        // Step 2: Verify OTP and Save ClientDetails
        [HttpPost("registration-verify-otp")]
        public async Task<IActionResult> VerifyOtp([FromBody] VerifyOtpRequest request)
        {
            var otpRecord = _context.EmailOtpVerifications
                .FirstOrDefault(o => o.Email == request.Email && o.OTP == request.Otp);

            if (otpRecord == null)
                return BadRequest("Invalid OTP.");

            if (otpRecord.ExpiresAt < DateTime.Now)
                return BadRequest("OTP expired.");

            otpRecord.IsVerified = true;
            _context.SaveChanges();

            // 🔍 Get temporary registration data from DB
            var tempData = _context.TempRegisterData
                .FirstOrDefault(t => t.Email == request.Email /*&& t.ExpiresAt > DateTime.Now*/);

            if (tempData == null)
                return BadRequest("Registration data expired. Please register again.");

            var requestData = JsonConvert.DeserializeObject<RegisterRequest>(tempData.JsonData);

            // After deserializing tempData
            var client = new ClientDetails
            {
                FirstName = requestData.FirstName,
                LastName = requestData.LastName,
                Email = requestData.Email,
                Username = requestData.Username,
                PasswordHash = PasswordHasher.HashPassword(requestData.Password),
                CompanyName = requestData.CompanyName,
                JobTitle = requestData.JobTitle,
                CreatedAt = DateTime.Now
            };

            _context.ClientDetails.Add(client);
            await _context.SaveChangesAsync(); // Save client to get generated ID

            await _defaultCustomFieldSeeder.SeedAsync(client.Id);

            var nextSubNumber = await _context.UserCredits.CountAsync() + 1;

            var formattedSubNumber = $"SUB-{nextSubNumber:D4}"; // e.g. SUB-0001
            var StartDate = DateTime.UtcNow;
            var EndDate = StartDate.AddMonths(1);

            await _stripe.SaveUserCreditsAsync(client.Id, "Basic", "Basic Default", formattedSubNumber, StartDate, EndDate, "Monthly", 0, null);

            // Cleanup temp data
            _context.TempRegisterData.Remove(tempData);
            _context.SaveChanges(); // Save everything

            var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
            var browser = EmailTrackingHelper.GetBrowserName(
                Request.Headers["User-Agent"]
            );

            if (request.trustthisdivice)
            {
                int r = RandomNumberGenerator.GetInt32(100000, 1000000);
                DateTime expiry = DateTime.Now.AddDays(30);

                client.TrustDiviceNumber = r;
                client.TrustExpiry = expiry;

                await _userRepository.Update(client);

                //return Ok(new { message = "Device trusted for 30 days", code = r });
            }
            var sessionId = await _sessions.CreateAsync(client.Id, false, Response);
            var token = _jwtService.GeneratenewToken(client.Username, client.Id, client.FirstName.ToString(), client.LastName.ToString(), sessionId);

            try
            {
                await _register.RegistrationDetect(client, ip, browser);
            }
            catch (Exception ex)
            {
                Console.WriteLine("Register  alert email failed: " + ex.Message);
            }


            return Ok(new
            {
                client.IsAdmin,
                Token = token,
                trustenumber = client.TrustDiviceNumber,
            });
        }

        [HttpPost("restpass_send-otp")]
        public async Task<IActionResult> SendOtp([FromQuery] string email)
        {
            if (string.IsNullOrWhiteSpace(email))
                return BadRequest(new { message = "Email is required." });

            var user = await _userRepository.GetUser(email);
            if (user == null)
                return NotFound(new { message = "Email does not exist. Please check your email address." });

            var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString();
            var userAgent = Request.Headers["User-Agent"].ToString();
            var browserName = EmailTrackingHelper.GetBrowserName(userAgent);
            string otp = OtpGenerator.GenerateSecureOtp();
            DateTime expiry = DateTime.UtcNow.AddMinutes(10);

            var otpEntry = new EmailOtpVerification
            {
                Email = email,
                OTP = otp,
                IsVerified = false,
                OtpType = "reset password",
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = expiry
            };

            _context.EmailOtpVerifications.Add(otpEntry);
            await _context.SaveChangesAsync();
            await _register.SendResetPasswordEmailAsync(email, otp, user.FirstName, ipAddress, browserName);

            return Ok(new
            {
                success = true,
                message = "OTP sent successfully"
            });
        }

        [HttpPost("verify-otp-and-reset-password")]
        public async Task<IActionResult> VerifyOtpAndResetPassword([FromQuery] string Email, [FromQuery] string Otp, [FromQuery] string NewPassword)
        {
            if (string.IsNullOrWhiteSpace(Email) ||
                string.IsNullOrWhiteSpace(Otp) ||
                string.IsNullOrWhiteSpace(NewPassword))
            {
                return BadRequest(new { message = "Email, OTP, and new password are required." });
            }

            var success = await _resetPassword.VerifyOtpAndResetPasswordAsync(Email, Otp, NewPassword);

            if (!success)
                return BadRequest(new { message = "OTP invalid or expired, or email not found." });

            return Ok(new { message = "Password reset successful." });
        }


        /// <summary>
        /// Sets a client's password without knowing the old one — the way back
        /// in for an account that cannot sign in.
        ///
        /// <c>profile/{clientId}/change-password</c> cannot help here: it
        /// verifies the current password first, which is precisely what is
        /// unknown when someone is locked out. This is the admin counterpart,
        /// so it proves the caller is an admin instead.
        /// </summary>
        [HttpPost("admin/set-password")]
        public async Task<IActionResult> SetPasswordByAdmin(
            [FromBody] AdminSetPasswordRequest request)
        {
            try
            {
                if (request == null || string.IsNullOrWhiteSpace(request.NewPassword))
                    return BadRequest(new { message = "A new password is required." });

                if (request.NewPassword.Length < 8)
                    return BadRequest(new { message = "New password must be at least 8 characters." });

                // Handing out someone else's account is the most dangerous
                // thing in this controller, so the caller has to be an admin.
                var isAdmin = await _context.ClientDetails
                    .AsNoTracking()
                    .Where(client => client.Id == request.RequestedBy)
                    .Select(client => (bool?)client.IsAdmin)
                    .FirstOrDefaultAsync();

                if (isAdmin != true)
                    return StatusCode(403, new { message = "Only an admin can set another user's password." });

                var identifier = request.Username?.Trim();

                var matches = await _context.ClientDetails
                    .Where(user =>
                        (request.ClientId > 0 && user.Id == request.ClientId) ||
                        (identifier != null && identifier != "" &&
                         (user.Username == identifier || user.Email == identifier)))
                    .ToListAsync();

                if (matches.Count == 0)
                    return NotFound(new { message = "No account matches that id or username." });

                // Login resolves a username with FirstOrDefault, so with two
                // matching rows it signs in whichever the database hands back
                // first. Setting the password on one of them would look like it
                // had worked and change nothing, so say so instead.
                if (matches.Count > 1)
                {
                    return BadRequest(new
                    {
                        message =
                            $"{matches.Count} accounts match that username or email " +
                            $"(ids {string.Join(", ", matches.Select(m => m.Id))}). " +
                            "Pass clientId to say which one."
                    });
                }

                var target = matches[0];
                target.PasswordHash = PasswordHasher.HashPassword(request.NewPassword);
                await _context.SaveChangesAsync();
                await _sessions.RevokeAllAsync(target.Id);

                return Ok(new
                {
                    success = true,
                    clientId = target.Id,
                    username = target.Username,
                    message = $"Password set for {target.Username}."
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = ex.Message });
            }
        }

        public class AdminSetPasswordRequest
        {
            /// <summary>The account to change. Use this, or Username.</summary>
            public int ClientId { get; set; }

            /// <summary>Username or email of the account, when the id is unknown.</summary>
            public string? Username { get; set; }

            public string NewPassword { get; set; } = "";

            /// <summary>Client id of the admin making the change.</summary>
            public int RequestedBy { get; set; }
        }

        /// <summary>
        /// Whether the signed-in admin is on the super-admin allowlist.
        ///
        /// Only so the admin page can hide the Accounts and Credits tabs from
        /// admins who would be refused anyway — every action still checks for
        /// itself, so a "true" from here grants nothing on its own.
        /// </summary>
        [Authorize]
        [HttpGet("admin/is-super-admin")]
        public async Task<IActionResult> IsSuperAdmin()
        {
            var check = await _superAdminGuard.AuthorizeAsync(User);

            return Ok(new { allowed = check.IsAllowed });
        }

        /// <summary>
        /// Creates a client account from the admin page (Settings &gt; Admin &gt;
        /// Accounts), for onboarding someone without sending them through
        /// sign-up.
        ///
        /// Limited to the client ids listed under <c>SuperAdmins:ClientIds</c>
        /// rather than to admins in general: this hands out working logins,
        /// so it is a narrower permission than the rest of the admin page.
        /// </summary>
        [Authorize]
        [HttpPost("admin/create-user")]
        public async Task<IActionResult> CreateUserByAdmin(
        [FromBody] AdminCreateUserRequest request)
        {
            var check = await _superAdminGuard.AuthorizeAsync(User);

            if (!check.IsAllowed)
                return StatusCode(check.StatusCode, new { message = check.Message });

            if (request == null ||
                string.IsNullOrWhiteSpace(request.Email) ||
                string.IsNullOrWhiteSpace(request.Username) ||
                string.IsNullOrWhiteSpace(request.Password))
            {
                return BadRequest(new
                {
                    message = "Email, username and password are required."
                });
            }

            try
            {
                // Check duplicate email/username
                if (await _context.ClientDetails.AnyAsync(x =>
                    x.Email == request.Email ||
                    x.Username == request.Username))
                {
                    return BadRequest(new
                    {
                        message = "Email or Username already exists."
                    });
                }

                var client = new ClientDetails
                {
                    FirstName = request.FirstName,
                    LastName = request.LastName,
                    Email = request.Email,
                    Username = request.Username,
                    PasswordHash = PasswordHasher.HashPassword(request.Password),
                    CompanyName = request.CompanyName,
                    JobTitle = request.JobTitle,
                    CreatedAt = DateTime.UtcNow
                };

                _context.ClientDetails.Add(client);
                await _context.SaveChangesAsync();

                // Default custom fields
                await _defaultCustomFieldSeeder.SeedAsync(client.Id);

                // Create default subscription
                var nextSubNumber =
                    await _context.UserCredits.CountAsync() + 1;

                var formattedSubNumber =
                    $"SUB-{nextSubNumber:D4}";

                var startDate = DateTime.UtcNow;
                var endDate = startDate.AddMonths(1);

                await _stripe.SaveUserCreditsAsync(
                    client.Id,
                    "Basic",
                    "Basic Default",
                    formattedSubNumber,
                    startDate,
                    endDate,
                    "Monthly",
                    0,
                    null);

                Console.WriteLine(
                    $"✅ Admin {check.CallerId} created client {client.Username} ({client.Id})");

                return Ok(new
                {
                    success = true,
                    message = "User created successfully.",
                    userId = client.Id
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    message = ex.Message
                });
            }
        }

        /// <summary>
        /// Signs an admin into one of their clients' accounts ("Sign in as this
        /// client" on the profile page). The issued token is an ordinary client
        /// token carrying no admin rights, so the session can do exactly what
        /// that client can do and nothing more.
        /// </summary>
        [Authorize]
        [HttpPost("admin/impersonate")]
        public async Task<IActionResult> ImpersonateClient([FromBody] ImpersonateRequest request)
        {
            try
            {
                if (request == null || request.TargetClientId <= 0)
                    return BadRequest(new { message = "A client to sign in as is required." });

                // The caller is identified from their own signed token, never
                // from the request body, so posting an admin's id is not enough
                // to impersonate anyone.
                if (!int.TryParse(User.FindFirst("UserId")?.Value, out var callerId))
                    return Unauthorized(new { message = "Sign in again and retry." });

                var admin = await _context.ClientDetails
                    .AsNoTracking()
                    .FirstOrDefaultAsync(client => client.Id == callerId);

                if (admin == null || !admin.IsAdmin)
                    return StatusCode(403, new { message = "Only an admin can sign in as a client." });

                var target = await _context.ClientDetails
                    .AsNoTracking()
                    .FirstOrDefaultAsync(client => client.Id == request.TargetClientId);

                if (target == null)
                    return NotFound(new { message = "Client not found." });
                if (target.IsSuspended) return Unauthorized(new { message = "This account is suspended." });

                if (target.Id == admin.Id)
                    return BadRequest(new { message = "You are already signed in as this account." });

                // Impersonation is worth a trail even without an audit table.
                Console.WriteLine(
                    $"Admin {admin.Username} ({admin.Id}) signed in as client {target.Username} ({target.Id})");

                var sessionId = await _sessions.CreateAsync(target.Id, false, Response);
                if (Guid.TryParseExact(User.FindFirst("sid")?.Value, "N", out var adminSessionId))
                    await _sessions.RevokeAsync(adminSessionId);
                var token = _jwtService.GeneratenewToken(
                    target.Username,
                    target.Id,
                    target.FirstName ?? "",
                    target.LastName ?? "", sessionId);

                return Ok(new
                {
                    Token = token,
                    ClientId = target.Id,
                    target.Username,
                    target.FirstName,
                    target.LastName,
                    target.Email,
                    // An impersonated session is never an admin session.
                    IsAdmin = false
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = ex.Message });
            }
        }

        public class ImpersonateRequest
        {
            /// <summary>Client whose account the admin wants to work inside.</summary>
            public int TargetClientId { get; set; }
        }

        /// <summary>
        /// Re-issues the caller's access token while its server session remains
        /// valid. A remembered session keeps its original 30-day deadline.
        ///
        /// [Authorize] is the whole check: a request only gets here carrying a
        /// token we signed that has not expired yet, so this can never revive a
        /// dead session — it slides a live one forward. The SPA calls it a few
        /// minutes before the current token's "exp".
        ///
        /// The account is re-read on every renewal rather than trusted from the
        /// claims, so a client deleted mid-session stops sliding instead of
        /// renewing indefinitely off a token issued before they were removed.
        /// </summary>
        [Authorize]
        [HttpPost("renew")]
        public async Task<IActionResult> RenewSession()
        {
            if (User.FindFirst("sid") == null && User.FindFirst("UserRole") == null)
                return Unauthorized(new { message = "Sign in again to start a secure session." });
            // Same claim the impersonation endpoint and the super-admin guard
            // read, so one signed token identifies the caller everywhere.
            if (!int.TryParse(User.FindFirst("UserId")?.Value, out var callerId) ||
                callerId <= 0)
            {
                return Unauthorized(new { message = "Sign in again and retry." });
            }

            var exists = await _context.ClientDetails
                .AsNoTracking()
                .AnyAsync(client => client.Id == callerId && !client.IsSuspended);

            if (!exists)
            {
                return Unauthorized(new { message = "This account is no longer active." });
            }

            if (Guid.TryParseExact(User.FindFirst("sid")?.Value, "N", out var sessionId))
            {
                await _context.AuthSessions.Where(session => session.Id == sessionId && !session.IsPersistent)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.ExpiresAt, DateTime.UtcNow.AddMinutes(60)));
            }
            return Ok(new { Token = _jwtService.RenewToken(User.Claims) });
        }

        [HttpPost("refresh")]
        public async Task<IActionResult> RefreshSession()
        {
            if (Request.Headers["X-Pitchkraft-Refresh"] != "1") return BadRequest();
            var refreshed = await _sessions.RefreshAsync(Request, Response);
            if (refreshed == null) return Unauthorized();
            var (session, user) = refreshed.Value;
            return Ok(new
            {
                Token = _jwtService.GeneratenewToken(user.Username, user.Id,
                    user.FirstName ?? "", user.LastName ?? "", session.Id),
                user.Id, user.Username, user.Email, user.FirstName, user.LastName, user.IsAdmin
            });
        }

        [Authorize]
        [HttpGet("session-status")]
        public IActionResult SessionStatus() => NoContent();

        [HttpPost("logout")]
        public async Task<IActionResult> Logout()
        {
            if (Request.Headers["X-Pitchkraft-Refresh"] != "1") return BadRequest();
            var current = await _sessions.RefreshAsync(Request, Response);
            if (current != null) await _sessions.RevokeAsync(current.Value.Session.Id);
            else if (User.Identity?.IsAuthenticated == true &&
                Guid.TryParseExact(User.FindFirst("sid")?.Value, "N", out var sessionId))
                await _sessions.RevokeAsync(sessionId);
            AuthSessionService.ClearCookie(Response);
            return NoContent();
        }

        public record SuspensionRequest(int ClientId, bool Suspend);

        [Authorize]
        [HttpPost("admin/suspension")]
        public async Task<IActionResult> SetSuspension([FromBody] SuspensionRequest request)
        {
            if (!Guid.TryParseExact(User.FindFirst("sid")?.Value, "N", out _) ||
                !int.TryParse(User.FindFirst("UserId")?.Value, out var callerId) ||
                !await _context.ClientDetails.AsNoTracking()
                    .AnyAsync(client => client.Id == callerId && client.IsAdmin)) return Forbid();
            if (request.ClientId <= 0 || request.ClientId == callerId) return BadRequest();
            var client = await _context.ClientDetails.FirstOrDefaultAsync(item => item.Id == request.ClientId);
            if (client == null) return NotFound();
            client.IsSuspended = request.Suspend;
            await _context.SaveChangesAsync();
            if (request.Suspend) await _sessions.RevokeAllAsync(client.Id);
            return NoContent();
        }

        // ---------------- PROFILE ----------------

        [HttpGet("profile/{clientId}")]
        public async Task<IActionResult> GetProfile(int clientId)
        {
            try
            {
                var user = await _context.ClientDetails
                    .AsNoTracking()
                    .FirstOrDefaultAsync(u => u.Id == clientId);

                if (user == null)
                    return NotFound(new { message = "User not found." });

                return Ok(new UserProfileDto
                {
                    Id = user.Id,
                    FirstName = user.FirstName,
                    LastName = user.LastName,
                    Email = user.Email,
                    Username = user.Username,
                    CompanyName = user.CompanyName,
                    JobTitle = user.JobTitle,
                    IsAdmin = user.IsAdmin,
                    CreatedAt = user.CreatedAt
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = ex.Message });
            }
        }

        [HttpPost("profile/{clientId}")]
        public async Task<IActionResult> UpdateProfile(int clientId, [FromBody] UpdateProfileRequest request)
        {
            try
            {
                if (request == null)
                    return BadRequest(new { message = "Invalid profile details." });

                if (string.IsNullOrWhiteSpace(request.FirstName) ||
                    string.IsNullOrWhiteSpace(request.LastName))
                    return BadRequest(new { message = "First and last name are required." });

                if (string.IsNullOrWhiteSpace(request.Email) ||
                    !request.Email.Contains("@"))
                    return BadRequest(new { message = "Enter a valid email address." });

                if (string.IsNullOrWhiteSpace(request.Username))
                    return BadRequest(new { message = "Username is required." });

                var user = await _context.ClientDetails
                    .FirstOrDefaultAsync(u => u.Id == clientId);

                if (user == null)
                    return NotFound(new { message = "User not found." });

                var email = request.Email.Trim();
                var username = request.Username.Trim();

                // Email and Username are both used to sign in, so they must stay unique.
                if (await _context.ClientDetails.AnyAsync(u => u.Id != clientId && u.Email == email))
                    return BadRequest(new { message = "That email is already in use." });

                if (await _context.ClientDetails.AnyAsync(u => u.Id != clientId && u.Username == username))
                    return BadRequest(new { message = "That username is already in use." });

                user.FirstName = request.FirstName.Trim();
                user.LastName = request.LastName.Trim();
                user.Email = email;
                user.Username = username;
                user.CompanyName = request.CompanyName?.Trim();
                user.JobTitle = request.JobTitle?.Trim();

                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = "Profile updated successfully.",
                    profile = new UserProfileDto
                    {
                        Id = user.Id,
                        FirstName = user.FirstName,
                        LastName = user.LastName,
                        Email = user.Email,
                        Username = user.Username,
                        CompanyName = user.CompanyName,
                        JobTitle = user.JobTitle,
                        IsAdmin = user.IsAdmin,
                        CreatedAt = user.CreatedAt
                    }
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = ex.Message });
            }
        }

        [HttpPost("profile/{clientId}/change-password")]
        public async Task<IActionResult> ChangePassword(int clientId, [FromBody] ChangePasswordRequest request)
        {
            try
            {
                if (request == null ||
                    string.IsNullOrWhiteSpace(request.CurrentPassword) ||
                    string.IsNullOrWhiteSpace(request.NewPassword))
                    return BadRequest(new { message = "Current and new password are required." });

                if (request.NewPassword.Length < 8)
                    return BadRequest(new { message = "New password must be at least 8 characters." });

                if (request.CurrentPassword == request.NewPassword)
                    return BadRequest(new { message = "New password must be different from the current password." });

                var user = await _context.ClientDetails
                    .FirstOrDefaultAsync(u => u.Id == clientId);

                if (user == null)
                    return NotFound(new { message = "User not found." });

                // Same SHA256 check the login flow uses.
                if (!VerifyPassword(request.CurrentPassword, user.PasswordHash))
                    return BadRequest(new { message = "Current password is incorrect." });

                user.PasswordHash = PasswordHasher.HashPassword(request.NewPassword);
                await _context.SaveChangesAsync();
                await _sessions.RevokeAllAsync(user.Id);

                return Ok(new { success = true, message = "Password changed successfully." });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = ex.Message });
            }
        }

    }
}
