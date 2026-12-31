using System.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;
using PitchGenApi.DTOs;
using PitchGenApi.Models;
using System;
using System.Linq;
using System.Threading.Tasks;
using PitchGenApi.Model.DTOs;
using PitchGenApi.Model;
using System.Text;
using Stripe;
using System.Reflection;
using System.Text.Json;
using PitchGenApi.Helpers;
using Serilog;
using System.Globalization;
using System.Text.Json.Serialization;
using System.Linq.Expressions;
using System.Security.Cryptography;
using PitchGenApi.Interfaces;
using PitchGenApi.Services;
using Microsoft.AspNetCore.Authorization;
using System.Net;




namespace PitchGenApi.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class CrmController : ControllerBase
    {
        public sealed class ContactDownloadNotificationRequest
        {
            public int ClientId { get; set; }
            public string? SourceType { get; set; }
            public string? SourceName { get; set; }
            public int SourceId { get; set; }
            public string? ContactSelection { get; set; }
            public int ContactCount { get; set; }
            public string? ColumnSelection { get; set; }
            public string[]? Columns { get; set; }
            public int EmptyColumnsExcluded { get; set; }
            public string? FileFormat { get; set; }
            public string? FileName { get; set; }
            public string? PageUrl { get; set; }
            public string? SourceLocation { get; set; }
            public string? Browser { get; set; }
            public string? OperatingSystem { get; set; }
            public string? Device { get; set; }
            public string? BrowserLanguage { get; set; }
        }

        [Authorize]
        [HttpPost("contact-download-notification")]
        public async Task<IActionResult> NotifyContactDownload([FromBody] ContactDownloadNotificationRequest request)
        {
            if (request.ClientId <= 0 || request.ContactCount <= 0 || request.Columns is not { Length: > 0 }
                || request.Columns.Length > 300 || request.SourceId < -1
                || request.SourceType is not ("List" or "View" or "Segment")
                || request.FileFormat is not ("CSV" or "Excel")
                || string.IsNullOrWhiteSpace(request.FileName))
                return BadRequest(new { message = "Invalid download details." });

            if (!await _context.ClientDetails.AnyAsync(client => client.Id == request.ClientId))
                return NotFound(new { message = "Client not found." });

            if (!int.TryParse(User.FindFirst("UserId")?.Value, out var downloaderId))
                return Unauthorized();
            var downloader = await _context.ClientDetails.AsNoTracking()
                .Where(item => item.Id == downloaderId)
                .Select(item => new { item.FirstName, item.LastName, item.Email, item.Username })
                .FirstOrDefaultAsync();
            if (downloader == null)
                return Unauthorized();

            string Clean(string? value) => WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(value) ? "Not available" : value.Trim()[..Math.Min(value.Trim().Length, 1000)]);
            var client = await _context.ClientDetails.AsNoTracking()
                .Where(item => item.Id == request.ClientId)
                .Select(item => new { item.CompanyName }).FirstAsync();
            var downloadedByName = $"{downloader.FirstName} {downloader.LastName}".Trim();
            var timestamp = DateTimeOffset.UtcNow;
            var values = new Dictionary<string, string>
            {
                ["DownloadedByName"] = Clean(string.IsNullOrEmpty(downloadedByName) ? downloader.Username : downloadedByName),
                ["DownloadedByEmail"] = Clean(downloader.Email),
                ["Workspace"] = Clean(client.CompanyName),
                ["SourceType"] = Clean(request.SourceType),
                ["SourceName"] = Clean(request.SourceName),
                ["SourceId"] = request.SourceId.ToString(CultureInfo.InvariantCulture),
                ["ContactSelection"] = Clean(request.ContactSelection),
                ["ContactCount"] = request.ContactCount.ToString("N0", CultureInfo.InvariantCulture),
                ["ColumnSelection"] = Clean(request.ColumnSelection),
                ["ColumnCount"] = request.Columns.Length.ToString(CultureInfo.InvariantCulture),
                ["EmptyColumnsExcluded"] = request.EmptyColumnsExcluded.ToString(CultureInfo.InvariantCulture),
                ["FileFormat"] = Clean(request.FileFormat),
                ["FileName"] = Clean(request.FileName),
                ["Status"] = "Successful",
                ["ColumnsDownloaded"] = string.Join(", ", request.Columns.Select(Clean)),
                ["Timestamp"] = timestamp.ToString("dd MMMM yyyy, HH:mm:ss 'UTC'", CultureInfo.InvariantCulture),
                ["IpAddress"] = Clean(HttpContext.Connection.RemoteIpAddress?.ToString()),
                ["PageUrl"] = Clean(request.PageUrl),
                ["SourceLocation"] = Clean(request.SourceLocation),
                ["Browser"] = Clean(request.Browser),
                ["OperatingSystem"] = Clean(request.OperatingSystem),
                ["Device"] = Clean(request.Device),
                ["BrowserLanguage"] = Clean(request.BrowserLanguage),
                ["UserAgent"] = Clean(Request.Headers.UserAgent.ToString())
            };
            await _emailSender.SendContactDownloadNotification(values);
            return Ok(new { message = "Notification sent." });
        }
        public sealed class SaveQaQuestionRequest
        {
            public int ClientId { get; set; }
            public string? Question { get; set; }
        }

        public sealed class DeleteQaQuestionRequest
        {
            public int ClientId { get; set; }
            public int QuestionId { get; set; }
        }

        [HttpGet("qa-questions")]
        public async Task<IActionResult> GetQaQuestions([FromQuery] int clientId)
        {
            if (clientId <= 0)
                return BadRequest(new { message = "Valid clientId is required." });

            var questions = await _context.UserQaQuestions.AsNoTracking()
                .Where(item => item.ClientId == clientId)
                .OrderBy(item => item.Id)
                .Select(item => new { item.Id, item.Question })
                .ToListAsync();

            return Ok(questions);
        }

        [HttpPost("qa-questions")]
        public async Task<IActionResult> SaveQaQuestion([FromBody] SaveQaQuestionRequest request)
        {
            var question = request?.Question?.Trim();
            if (request == null || request.ClientId <= 0 || string.IsNullOrWhiteSpace(question) || question.Length > 500)
                return BadRequest(new { message = "Valid clientId and a question up to 500 characters are required." });

            if (!await _context.ClientDetails.AnyAsync(client => client.Id == request.ClientId))
                return NotFound(new { message = "Client not found." });

            var item = new UserQaQuestion
            {
                ClientId = request.ClientId,
                Question = question,
                CreatedAt = DateTime.UtcNow
            };
            _context.UserQaQuestions.Add(item);
            await _context.SaveChangesAsync();

            return Ok(new { item.Id, item.Question });
        }

        [HttpPost("qa-questions/delete")]
        public async Task<IActionResult> DeleteQaQuestion([FromBody] DeleteQaQuestionRequest request)
        {
            if (request == null || request.ClientId <= 0 || request.QuestionId <= 0)
                return BadRequest(new { message = "Valid clientId and questionId are required." });

            var item = await _context.UserQaQuestions.FirstOrDefaultAsync(question =>
                question.Id == request.QuestionId && question.ClientId == request.ClientId);
            if (item == null)
                return NotFound(new { message = "Question not found." });

            _context.UserQaQuestions.Remove(item);
            await _context.SaveChangesAsync();
            return Ok(new { item.Id });
        }

        public sealed class DeleteClientDataRequest
        {
            public int ClientId { get; set; }
            public string? SpecialKey { get; set; }
        }

        [HttpPost("delete-client-data")]
        public async Task<IActionResult> DeleteClientData(
            [FromBody] DeleteClientDataRequest request,
            [FromServices] IConfiguration configuration,
            CancellationToken cancellationToken)
        {
            if (request == null || request.ClientId <= 0)
                return BadRequest(new { message = "Valid clientId is required." });

            var configuredKey = configuration["ClientPurge:Key"];
            if (string.IsNullOrWhiteSpace(configuredKey) || configuredKey.Length < 32)
                return StatusCode(503, new { message = "Client purge key is not configured." });

            var expected = SHA256.HashData(Encoding.UTF8.GetBytes(configuredKey));
            var provided = SHA256.HashData(Encoding.UTF8.GetBytes(request.SpecialKey ?? string.Empty));
            if (!CryptographicOperations.FixedTimeEquals(expected, provided))
                return Unauthorized(new { message = "Invalid special key." });

            try
            {
                var deleted = await ClientPurgeService.DeleteAsync(_context, request.ClientId, cancellationToken);
                return deleted == null
                    ? NotFound(new { message = "Client not found." })
                    : Ok(new { clientId = request.ClientId, deleted });
            }
            catch (ClientPurgeCollisionException)
            {
                return Conflict(new { message = "A separate legacy account has the same client ID; its rows cannot be safely distinguished." });
            }
        }

        // shortcut: These management routes trust clientId; add authentication before public exposure.
        [HttpGet("website-contact-integrations")]
        public async Task<IActionResult> GetWebsiteContactIntegrations([FromQuery] int clientId)
        {
            if (clientId <= 0)
                return BadRequest(new { message = "Client ID is required." });

            var integrations = await _context.website_api_keys.AsNoTracking()
                .Where(item => item.client_id == clientId)
                .OrderByDescending(item => item.created_at)
                .Select(item => new { item.id, item.website_name, item.data_file_id, item.created_at })
                .ToListAsync();

            return Ok(integrations);
        }

        [HttpPost("website-contact-integrations")]
        public async Task<IActionResult> CreateWebsiteContactIntegration([FromBody] CreateWebsiteIntegrationRequest request)
        {
            if (request == null || request.ClientId <= 0 || string.IsNullOrWhiteSpace(request.WebsiteName))
                return BadRequest(new { message = "Client and website name are required." });

            if (!await _context.ClientDetails.AnyAsync(client => client.Id == request.ClientId))
                return BadRequest(new { message = "Client not found." });

            var name = request.WebsiteName.Trim();
            if (name.Length > 120)
                return BadRequest(new { message = "Website name must be at most 120 characters." });

            if (await _context.website_api_keys.AnyAsync(item =>
                item.client_id == request.ClientId && item.website_name == name))
                return Conflict(new { message = "This website already has a contact integration." });

            var key = "pk_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

            var strategy = _context.Database.CreateExecutionStrategy();
            var created = await strategy.ExecuteAsync(async () =>
            {
                _context.ChangeTracker.Clear();
                await using var transaction = await _context.Database.BeginTransactionAsync();

                var list = new DataFile
                {
                    client_id = request.ClientId,
                    name = name,
                    data_file_name = name,
                    description = "Website contact form",
                    created_at = DateTime.UtcNow
                };
                _context.data_files.Add(list);
                await _context.SaveChangesAsync();

                var integration = new WebsiteContactIntegration
                {
                    client_id = request.ClientId,
                    data_file_id = list.id,
                    website_name = name,
                    key_hash = hash,
                    created_at = DateTime.UtcNow
                };
                _context.website_api_keys.Add(integration);
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                return new { integration.id, DataFileId = list.id };
            });

            return Ok(new { created.id, websiteName = name, created.DataFileId, apiKey = key });
        }

        [HttpPost("website-contact-integrations/regenerate")]
        public async Task<IActionResult> RegenerateWebsiteContactKey([FromBody] RegenerateWebsiteKeyRequest request)
        {
            if (request == null || request.ClientId <= 0 || request.IntegrationId <= 0)
                return BadRequest(new { message = "Client and website integration are required." });

            var integration = await _context.website_api_keys.FirstOrDefaultAsync(item =>
                item.id == request.IntegrationId && item.client_id == request.ClientId);
            if (integration == null)
                return NotFound(new { message = "Website integration not found." });

            var key = "pk_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            integration.key_hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            await _context.SaveChangesAsync();

            return Ok(new { websiteName = integration.website_name, apiKey = key });
        }

        [HttpPost("website-contact")]
        public async Task<IActionResult> ReceiveWebsiteContact([FromBody] WebsiteContactRequest request)
        {
            var key = Request.Headers["X-Pitchkraft-Api-Key"].ToString();

            if (!key.StartsWith("pk_", StringComparison.Ordinal) ||
                key.Length != 67)
            {
                return Unauthorized(new { message = "Invalid API key." });
            }

            var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(key)));

            var integration = await _context.website_api_keys
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.key_hash == hash);

            if (integration == null)
                return Unauthorized(new { message = "Invalid API key." });

            if (request == null ||
                (string.IsNullOrWhiteSpace(request.FullName) &&
                 (string.IsNullOrWhiteSpace(request.FirstName) || string.IsNullOrWhiteSpace(request.LastName))) ||
                string.IsNullOrWhiteSpace(request.Email))
            {
                return BadRequest(new
                {
                    message = "Full name or first and last name, and email are required."
                });
            }

            var hasFirstAndLastName = !string.IsNullOrWhiteSpace(request.FirstName) &&
                                      !string.IsNullOrWhiteSpace(request.LastName);
            var name = hasFirstAndLastName
                ? $"{request.FirstName.Trim()} {request.LastName.Trim()}"
                : request.FullName.Trim();
            var email = request.Email.Trim();
            var company = request.CompanyName?.Trim();
            var phone = request.PhoneNumber?.Trim();
            var message = request.Message?.Trim();

            if (name.Length > 300 ||
                email.Length > 320 ||
                !System.Net.Mail.MailAddress.TryCreate(email, out var parsedEmail) ||
                !parsedEmail.Address.Equals(
                    email, StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest(new
                {
                    message = "Invalid full name or email."
                });
            }

            if (company?.Length > 300)
                return BadRequest(new { message = "Company name is too long." });

            if (phone?.Length > 50)
                return BadRequest(new { message = "Phone number is too long." });

            if (message?.Length > 10000)
                return BadRequest(new { message = "Message is too long." });

            var parts = hasFirstAndLastName
                ? new[] { request.FirstName.Trim(), request.LastName.Trim() }
                : name.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);

            var now = DateTime.UtcNow;
            var strategy = _context.Database.CreateExecutionStrategy();
            var result = await strategy.ExecuteAsync(async () =>
            {
                _context.ChangeTracker.Clear();
                await using var transaction = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable);

                var contact = await _context.contacts
                    .Where(x => x.email == email && x.DataFileId.HasValue &&
                        _context.data_files.Any(file => file.id == x.DataFileId &&
                            file.client_id == integration.client_id))
                    .OrderByDescending(x => x.DataFileId == integration.data_file_id)
                    .ThenBy(x => x.id)
                    .FirstOrDefaultAsync();
                var isRepeat = contact != null;
                string? enquiryLabel = null;

                if (contact == null)
                {
                    contact = new Contact
                    {
                        DataFileId = integration.data_file_id,
                        full_name = name,
                        first_name = parts[0],
                        last_name = parts.Length > 1 ? parts[1] : "",
                        email = email,
                        CompanyTelephone = phone,
                        company_name = company,
                        created_at = now
                    };
                    _context.contacts.Add(contact);
                    await _context.SaveChangesAsync();

                    _context.Notifications.Add(new Notification
                    {
                        ClientId = integration.client_id,
                        ContactId = contact.id,
                        Email = email,
                        Source = NotificationSource.WebsiteContact.ToString(),
                        CreatedAt = now
                    });
                    await _context.SaveChangesAsync();
                }

                if (isRepeat)
                {
                    var repeatCount = await _context.Set<Notes>().CountAsync(note =>
                        note.ClientId == integration.client_id && note.ContactId == contact!.id &&
                        note.Note.StartsWith("<p><strong>Source: Website contact</strong></p><p><strong>") &&
                        note.Note.Contains(" enquiry</strong></p>"));
                    var enquiryNumber = repeatCount + 2;
                    var suffix = enquiryNumber % 100 is >= 11 and <= 13 ? "th" :
                        (enquiryNumber % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
                    enquiryLabel = enquiryNumber switch
                    {
                        2 => "Second",
                        3 => "Third",
                        4 => "Fourth",
                        _ => $"{enquiryNumber}{suffix}"
                    };

                    _context.Notifications.Add(new Notification
                    {
                        ClientId = integration.client_id,
                        ContactId = contact!.id,
                        Email = email,
                        Source = NotificationSource.WebsiteContactRepeat.ToString(),
                        CreatedAt = now
                    });
                    await _context.SaveChangesAsync();
                }

                if (isRepeat || !string.IsNullOrWhiteSpace(message))
                {
                    var noteBody = System.Net.WebUtility.HtmlEncode(message ?? "")
                        .Replace("\r\n", "\n").Replace("\n", "<br />");
                    _context.Set<Notes>().Add(new Notes
                    {
                        ClientId = integration.client_id,
                        ContactId = contact.id,
                        Note = $"<p><strong>Source: Website contact</strong></p>" +
                            (isRepeat ? $"<p><strong>{enquiryLabel} enquiry</strong></p>" : "") +
                            (noteBody.Length > 0 ? $"<p>{noteBody}</p>" : ""),
                        CreatedAt = now
                    });
                    await _context.SaveChangesAsync();
                }

                await transaction.CommitAsync();
                return (contactId: contact.id, enquiryLabel);
            });

            return Ok(new
            {
                message = result.enquiryLabel == null
                    ? "Contact created successfully."
                    : $"{result.enquiryLabel} enquiry added to existing contact.",
                result.contactId
            });
        }


        public sealed class SetLinkedInMessagePinRequest
        {
            public int ClientId { get; set; }
            public int ContactId { get; set; }
            public long MessageId { get; set; }
            public bool IsPinned { get; set; }
        }

        [HttpPost("linkedin-messages/set-pin")]
        public async Task<IActionResult> SetLinkedInMessagePin([FromBody] SetLinkedInMessagePinRequest request)
        {
            if (request == null || request.ClientId <= 0 || request.ContactId <= 0 || request.MessageId <= 0)
                return BadRequest(new { success = false, message = "Valid client, contact and message are required." });

            var message = await _context.LinkedInMessages.FirstOrDefaultAsync(m =>
                m.ClientId == request.ClientId && m.ContactId == request.ContactId &&
                m.Id == request.MessageId && m.IsSent);
            if (message == null)
                return NotFound(new { success = false, message = "LinkedIn message not found for this contact." });

            message.IsPinned = request.IsPinned;
            await _context.SaveChangesAsync();
            return Ok(new { success = true, message.IsPinned });
        }

        // Order the matching query before Skip/Take. Property names are resolved
        // against mapped model properties, never interpolated into SQL.
        private async Task<IOrderedQueryable<PitchGenApi.Models.Contact>> SortContactsAsync(
            IQueryable<PitchGenApi.Models.Contact> query, int clientId, string? sortBy, string? direction)
        {
            var descending = string.Equals(direction, "desc", StringComparison.OrdinalIgnoreCase);
            var key = (sortBy ?? "id").Trim();
            string Normalize(string value) => new string(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
            if (key.StartsWith("custom_", StringComparison.OrdinalIgnoreCase)) key = key.Substring(7);
            if (Normalize(key) == "fullname")
                return OrderContactText(query, c => (c.full_name ?? "").Trim() != "" ? c.full_name :
                    ((c.first_name ?? "") + " " + (c.last_name ?? "")).Trim() != ""
                        ? (c.first_name ?? "") + " " + (c.last_name ?? "") : c.email, descending);
            var property = typeof(PitchGenApi.Models.Contact).GetProperties()
                .FirstOrDefault(p => Normalize(p.Name) == Normalize(key) &&
                    (p.PropertyType == typeof(string) || p.PropertyType.IsValueType));
            if (property != null)
            {
                var parameter = Expression.Parameter(typeof(PitchGenApi.Models.Contact), "c");
                if (property.PropertyType == typeof(string))
                    return OrderContactText(query, Expression.Lambda<Func<PitchGenApi.Models.Contact, string?>>(
                        Expression.Property(parameter, property), parameter), descending);
                var selector = Expression.Lambda(Expression.Property(parameter, property), parameter);
                var call = Expression.Call(typeof(Queryable), descending ? "OrderByDescending" : "OrderBy",
                    new[] { typeof(PitchGenApi.Models.Contact), property.PropertyType }, query.Expression, Expression.Quote(selector));
                return ((IOrderedQueryable<PitchGenApi.Models.Contact>)query.Provider.CreateQuery<PitchGenApi.Models.Contact>(call)).ThenBy(c => c.id);
            }
            switch (Normalize(key))
            {
                case "dataintegrityconfidence":
                    return OrderContacts(query, c => _context.contact_validations.Where(v => v.ClientId == clientId && v.ContactId == c.id).Select(v => v.DataIntegrityConfidence).FirstOrDefault(), descending);
                case "livecontactconfidence":
                    return OrderContacts(query, c => _context.contact_validations.Where(v => v.ClientId == clientId && v.ContactId == c.id).Select(v => v.LiveContactConfidence).FirstOrDefault(), descending);
                case "emailvalidityconfidence":
                    return OrderContacts(query, c => _context.contact_validations.Where(v => v.ClientId == clientId && v.ContactId == c.id).Select(v => v.EmailValidityConfidence).FirstOrDefault(), descending);
                case "contactfitconfidence":
                    return OrderContacts(query, c => _context.contact_validations.Where(v => v.ClientId == clientId && v.ContactId == c.id).Select(v => v.ContactFitConfidence).FirstOrDefault(), descending);
                case "haswebsearchdata":
                    return OrderContacts(query, c => c.web_search_data != null && c.web_search_data != "", descending);
                case "hasnotes":
                    return OrderContacts(query, c => _context.Notes.Any(n => n.ClientId == clientId && n.ContactId == c.id), descending);
                case "unsubscribe":
                    return OrderContacts(query, c => _context.UnsubscribedContacts.Any(u => u.ClientId == clientId && u.Email == c.email), descending);
                case "haslinkedininfo":
                    return OrderContacts(query, c => c.linkedIninformation != null && c.linkedIninformation != "", descending);
            }
            var fields = await _context.crm_custom_fields.AsNoTracking().Where(f => f.client_id == clientId).ToListAsync();
            var field = fields.FirstOrDefault(f => Normalize(f.field_name) == Normalize(key) || Normalize(f.field_key ?? "") == Normalize(key));
            if (field != null)
                return OrderContactText(query, c => _context.contact_custom_field_values.Where(v => v.field_id == field.id && v.contact_id == c.id).Select(v => v.value).FirstOrDefault(), descending);
            return query.OrderBy(c => c.id);
        }

        private static IOrderedQueryable<PitchGenApi.Models.Contact> OrderContactText(
            IQueryable<PitchGenApi.Models.Contact> query,
            Expression<Func<PitchGenApi.Models.Contact, string?>> selector, bool descending)
        {
            // Keep blanks last, ignore case/outer spaces and put digit-led text
            // after alphabetical text in ascending order (before it descending).
            var value = Expression.Call(Expression.Call(
                Expression.Coalesce(selector.Body, Expression.Constant("")),
                typeof(string).GetMethod(nameof(string.Trim), Type.EmptyTypes)!),
                typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!);
            var text = Expression.Lambda<Func<PitchGenApi.Models.Contact, string>>(value, selector.Parameters);
            var blank = Expression.Lambda<Func<PitchGenApi.Models.Contact, bool>>(
                Expression.Equal(value, Expression.Constant("")), selector.Parameters);
            Expression digit = Expression.Constant(false);
            foreach (var character in "0123456789")
                digit = Expression.OrElse(digit, Expression.Call(value,
                    typeof(string).GetMethod(nameof(string.StartsWith), new[] { typeof(string) })!,
                    Expression.Constant(character.ToString())));
            var numericPrefix = Expression.Lambda<Func<PitchGenApi.Models.Contact, bool>>(digit, selector.Parameters);
            var ordered = query.OrderBy(blank);
            return (descending
                ? ordered.ThenByDescending(numericPrefix).ThenByDescending(text)
                : ordered.ThenBy(numericPrefix).ThenBy(text)).ThenBy(c => c.id);
        }

        private static IOrderedQueryable<PitchGenApi.Models.Contact> OrderContacts<T>(
            IQueryable<PitchGenApi.Models.Contact> query, Expression<Func<PitchGenApi.Models.Contact, T>> selector, bool descending) =>
            (descending ? query.OrderByDescending(selector) : query.OrderBy(selector)).ThenBy(c => c.id);

        private readonly AppDbContext _context;
        private readonly ContactRepository _contactRepository;
        private readonly IUnsubscribeRepository _unsubscribeRepository;
        private readonly IRegisterEmailSender _emailSender;

        public CrmController(AppDbContext context, ContactRepository contactRepository, IUnsubscribeRepository unsubscribeRepository, IRegisterEmailSender emailSender)
        {
            _context = context;
            _contactRepository = contactRepository;
            _unsubscribeRepository = unsubscribeRepository;
            _emailSender = emailSender;
        }

        // ===========================================================
        // AUDIENCE ASSURANCE COLUMNS
        //
        // Every list view gets the validation scores as ordinary
        // columns. The table generates its columns from the keys each
        // row carries and flattens one level of nesting, so returning
        // one nested object per contact is all it takes for the
        // columns to appear — the same mechanism custom attributes
        // already use.
        //
        // A contact with no validation row returns nulls, and the
        // table drops a column no row has a value for, so these stay
        // invisible until a check has actually been run.
        // ===========================================================

        /// <summary>
        /// The pre-enrichment copies for a page of contacts, keyed by contact
        /// id and then by the heading the grid shows them under.
        ///
        /// One helper rather than the same twenty lines in three endpoints: the
        /// heading is the grid's column name, so three copies that disagreed
        /// about it would put the same backup under two different titles
        /// depending on which grid was open.
        ///
        /// Takes the already-paginated ids, like the validation loader above —
        /// a contact only has rows here once something has actually been
        /// overwritten, so this is a small read on a small set.
        /// </summary>
        private async Task<Dictionary<int, Dictionary<string, string?>>> LoadOriginalValuesAsync(
            int clientId,
            List<int> contactIds)
        {
            if (contactIds.Count == 0)
                return new Dictionary<int, Dictionary<string, string?>>();

            var rows = await _context.contact_original_values
                .AsNoTracking()
                .Where(row => row.ClientId == clientId && contactIds.Contains(row.ContactId))
                .ToListAsync();

            if (rows.Count == 0)
                return new Dictionary<int, Dictionary<string, string?>>();

            // Only loaded when there is something to name: most clients have
            // no custom attributes among their enriched columns, and the
            // headings for contact columns are compiled in.
            var customFields = rows.Any(row =>
                    DataEnhancementFields.TryParseCustomKey(row.FieldKey, out _))
                ? await _context.crm_custom_fields
                    .AsNoTracking()
                    .Where(field => field.client_id == clientId)
                    .ToListAsync()
                : new List<CrmCustomField>();

            return ContactOriginalValues.ByContact(rows, customFields);
        }

        /// <summary>
        /// Validation rows for a page of contacts, keyed by contact id.
        ///
        /// Only for call sites holding a genuinely small, already-paginated
        /// list. For an unbounded set — every contact in a list or a segment —
        /// use the IQueryable overload instead, which never ships the ids.
        /// </summary>
        private async Task<Dictionary<int, ContactValidation>> LoadValidationsAsync(
            int clientId,
            List<int> contactIds)
        {
            if (contactIds.Count == 0)
                return new Dictionary<int, ContactValidation>();

            var rows = await _context.contact_validations
                .AsNoTracking()
                .Where(v => v.ClientId == clientId && contactIds.Contains(v.ContactId))
                .ToListAsync();

            return rows.ToDictionary(v => v.ContactId);
        }

        /// <summary>
        /// Validation rows for whatever set of contacts a query describes.
        ///
        /// The list and segment views load every contact they hold rather than
        /// a page, so passing their ids back to the server would mean shipping
        /// tens of thousands of integers up the wire to ask about them. This
        /// sends the *description* of the set instead — one set-based join
        /// SQL Server resolves against the (client_id, contact_id) index —
        /// so the cost grows with the number of validated contacts rather
        /// than with the size of the list being viewed.
        /// </summary>
        private async Task<Dictionary<int, ContactValidation>> LoadValidationsAsync(
            int clientId,
            IQueryable<int> contactIdQuery)
        {
            var rows = await _context.contact_validations
                .AsNoTracking()
                .Where(v => v.ClientId == clientId && contactIdQuery.Contains(v.ContactId))
                .ToListAsync();

            return rows.ToDictionary(v => v.ContactId);
        }

        /// <summary>
        /// The validation fields for one contact, in the shape the grid
        /// flattens into columns. Null for a contact that has never been
        /// checked, which keeps the columns off an unvalidated list.
        /// </summary>
        private static object? ValidationColumnsFor(
            IReadOnlyDictionary<int, ContactValidation> validations,
            int contactId)
        {
            if (!validations.TryGetValue(contactId, out var v))
                return null;

            return ValidationColumnsFor(v);
        }

        private static object? ValidationColumnsFor(ContactValidation? v)
        {
            if (v == null)
                return null;

            // The grid shows the four scores in one "Checks" cell, so it needs a
            // single column key to hang that cell on. `checks` carries how many
            // checks have actually run: the renderer ignores the number and
            // builds the chips from the individual scores, but the table drops
            // any column no row has a value for, so a zero here is what keeps
            // the column off a list nothing has been run against.
            var checksRun =
                (v.ContactFitConfidence.HasValue ? 1 : 0) +
                (v.DataIntegrityConfidence.HasValue ? 1 : 0) +
                (v.LiveContactConfidence.HasValue ? 1 : 0) +
                (v.EmailValidityConfidence.HasValue ? 1 : 0) +
                (v.DataEnhancementConfidence.HasValue ? 1 : 0);

            // The most recent of the four, so one column can answer "is any of
            // this still worth trusting?" without four date columns to read.
            var lastChecked = new[]
            {
                v.ContactFitCheckedAt,
                v.DataIntegrityCheckedAt,
                v.LiveContactCheckedAt,
                v.EmailCheckedAt,
                v.DataEnhancementCheckedAt
            }.Where(date => date.HasValue).Max();

            return new
            {
                checks = checksRun == 0 ? (int?)null : checksRun,
                lastChecked,
                contactFitConfidence = v.ContactFitConfidence,
                contactFitComments = v.ContactFitComments,
                contactFitCheckedAt = v.ContactFitCheckedAt,
                contactFitCompanyVerdict = v.ContactFitCompanyVerdict,
                contactFitRoleVerdict = v.ContactFitRoleVerdict,
                dataIntegrityConfidence = v.DataIntegrityConfidence,
                dataIntegrityComments = v.DataIntegrityComments,
                dataIntegrityCheckedAt = v.DataIntegrityCheckedAt,
                liveContactConfidence = v.LiveContactConfidence,
                liveContactComments = v.LiveContactComments,
                liveContactCheckedAt = v.LiveContactCheckedAt,
                liveContactCompanyVerdict = v.LiveContactCompanyVerdict,
                liveContactTitleVerdict = v.LiveContactTitleVerdict,
                emailValidityConfidence = v.EmailValidityConfidence,
                emailValidityComments = v.EmailValidityComments,
                emailCheckedAt = v.EmailCheckedAt,
                dataEnhancementConfidence = v.DataEnhancementConfidence,
                dataEnhancementComments = v.DataEnhancementComments,
                dataEnhancementCheckedAt = v.DataEnhancementCheckedAt,
                insightsConfidence = v.InsightsConfidence,
                insightsComments = v.InsightsComments,
                insightsCheckedAt = v.InsightsCheckedAt,
                insightsResultJson = v.InsightsResultJson,
                validationSources = v.SourcesJson,
                // The raw JSON, parsed in the browser like validationSources is.
                // Sending these as arrays would make them column candidates in
                // the auto-generated grid, which is the one thing they must not
                // become - they are read by the score cells, never displayed.
                contactFitSuggestions = v.ContactFitSuggestionsJson,
                dataIntegritySuggestions = v.DataIntegritySuggestionsJson,
                liveContactSuggestions = v.LiveContactSuggestionsJson,
                emailValiditySuggestions = v.EmailValiditySuggestionsJson,
                dataEnhancementSuggestions = v.DataEnhancementSuggestionsJson,
                isVerified = v.IsVerified,
                verifiedAt = v.VerifiedAt,
                // The raw JSON, parsed in the browser like validationSources
                // is, and for the same reason: an object here would become a
                // column of its own in the auto-generated grid.
                manualScores = v.ManualScoresJson
            };
        }

        /// <summary>
        /// The account's time zone, as chosen in Settings. It decides the day a
        /// Today / Yesterday / Tomorrow filter means, so a saved view filters on
        /// the account's day rather than on the server's. UTC when the account
        /// has never chosen one, or named a zone this machine does not know.
        /// </summary>
        private async Task<TimeZoneInfo> GetClientTimeZoneAsync(int clientId)
        {
            var timeZoneId = await _context.UserDateTimeSettings
                .AsNoTracking()
                .Where(settings => settings.ClientId == clientId)
                .Select(settings => settings.TimeZone)
                .FirstOrDefaultAsync();

            if (string.IsNullOrWhiteSpace(timeZoneId))
                return TimeZoneInfo.Utc;

            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId.Trim());
            }
            catch (Exception)
            {
                return TimeZoneInfo.Utc;
            }
        }

        private static List<string> ViewFilterValues(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return new List<string>();
            var value = raw.Trim();
            if (value.StartsWith("["))
            {
                try
                {
                    return JsonSerializer.Deserialize<List<string>>(value)?
                        .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList()
                        ?? new List<string>();
                }
                catch { }
            }
            return new List<string> { value };
        }

        private static IQueryable<Contact> ApplyViewStringFilter(
            IQueryable<Contact> query,
            Expression<Func<Contact, string?>> selector,
            FilterConditionDto condition)
        {
            var values = ViewFilterValues(condition.Value);
            var op = condition.Operator?.Trim() ?? "";
            var parameter = selector.Parameters[0];
            var valueExpression = Expression.Coalesce(selector.Body, Expression.Constant(""));
            Expression? body = null;

            foreach (var value in values.DefaultIfEmpty(""))
            {
                Expression comparison = op switch
                {
                    "contains" => Expression.Call(valueExpression, nameof(string.Contains), Type.EmptyTypes, Expression.Constant(value)),
                    "startsWith" => Expression.Call(valueExpression, nameof(string.StartsWith), Type.EmptyTypes, Expression.Constant(value)),
                    "endsWith" => Expression.Call(valueExpression, nameof(string.EndsWith), Type.EmptyTypes, Expression.Constant(value)),
                    "equals" => Expression.Equal(valueExpression, Expression.Constant(value)),
                    "notEquals" => Expression.NotEqual(valueExpression, Expression.Constant(value)),
                    "isEmpty" => Expression.Equal(valueExpression, Expression.Constant("")),
                    "isNotEmpty" => Expression.NotEqual(valueExpression, Expression.Constant("")),
                    _ => Expression.Constant(true)
                };

                body = body == null
                    ? comparison
                    : op == "notEquals"
                        ? Expression.AndAlso(body, comparison)
                        : Expression.OrElse(body, comparison);
            }

            return query.Where(Expression.Lambda<Func<Contact, bool>>(body!, parameter));
        }

        private bool TryApplyViewFiltersInDatabase(
            IQueryable<Contact> source,
            FiltersPayload? payload,
            int clientId,
            out IQueryable<Contact> filtered)
        {
            filtered = source;
            var groups = TrackingFilterHelper.NormalizeGroups(payload);
            var conditions = groups.SelectMany(g => g.Conditions ?? new List<FilterConditionDto>())
                .Where(TrackingFilterHelper.IsCompleteCondition).ToList();

            // Sequential Where clauses are exactly equivalent only for AND views.
            var hasOr = groups.Skip(1).Any(g => string.Equals(g.JoinWithPrevious, "OR", StringComparison.OrdinalIgnoreCase)) ||
                conditions.Skip(1).Any(c => string.Equals(c.JoinWithPrevious, "OR", StringComparison.OrdinalIgnoreCase));
            if (hasOr)
            {
                // A common dropdown shape is saved as:
                // custom_X = A OR custom_X = B OR custom_X = C.
                // It is exactly equivalent to one SQL IN predicate.
                var firstField = conditions.FirstOrDefault()?.Field?.Trim() ?? "";
                var isSingleCustomFieldEqualsGroup = groups.Count == 1 &&
                    conditions.Count > 0 &&
                    firstField.StartsWith("custom_", StringComparison.OrdinalIgnoreCase) &&
                    conditions.All(c =>
                        string.Equals(c.Field?.Trim(), firstField, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(c.Operator?.Trim(), "equals", StringComparison.OrdinalIgnoreCase)) &&
                    conditions.Skip(1).All(c =>
                        string.Equals(c.JoinWithPrevious, "OR", StringComparison.OrdinalIgnoreCase));

                if (!isSingleCustomFieldEqualsGroup)
                    return false;

                var fieldName = firstField.Substring("custom_".Length);
                var selectedValues = conditions
                    .SelectMany(c => ViewFilterValues(c.Value))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                filtered = source.Where(c => _context.contact_custom_field_values.Any(v =>
                    v.contact_id == c.id &&
                    _context.crm_custom_fields.Any(f =>
                        f.id == v.field_id && f.client_id == clientId &&
                        (f.field_key == fieldName || f.field_name == fieldName)) &&
                    selectedValues.Contains(v.value!)));
                return true;
            }

            // "Today" is not a value any column holds: a relative day has to be
            // resolved against the account's time zone, which the in-memory path
            // does.
            if (RelativeDateFilterHelper.UsesRelativeDays(payload))
                return false;

            var candidate = source;
            foreach (var condition in conditions)
            {
                var field = condition.Field?.Trim() ?? "";
                var op = condition.Operator?.Trim() ?? "";
                if (TrackingFilterHelper.IsTrackingField(field) ||
                    ValidationFilterHelper.IsValidationField(field) ||
                    op is "gt" or "lt" or "gte" or "lte" or "before" or "after")
                    return false;

                if (field.StartsWith("custom_", StringComparison.OrdinalIgnoreCase))
                {
                    var fieldName = field.Substring("custom_".Length);
                    var values = ViewFilterValues(condition.Value);
                    if ((values.Count > 1 && op != "equals" && op != "notEquals") ||
                        (op != "equals" && op != "notEquals" && op != "contains" && op != "isEmpty" && op != "isNotEmpty"))
                        return false;
                    var target = values.FirstOrDefault() ?? "";
                    if (op == "isEmpty")
                        candidate = candidate.Where(c => !_context.contact_custom_field_values.Any(v => v.contact_id == c.id &&
                            _context.crm_custom_fields.Any(f => f.id == v.field_id && f.client_id == clientId && (f.field_key == fieldName || f.field_name == fieldName)) && v.value != null && v.value != ""));
                    else if (op == "isNotEmpty")
                        candidate = candidate.Where(c => _context.contact_custom_field_values.Any(v => v.contact_id == c.id &&
                            _context.crm_custom_fields.Any(f => f.id == v.field_id && f.client_id == clientId && (f.field_key == fieldName || f.field_name == fieldName)) && v.value != null && v.value != ""));
                    else if (op == "contains")
                        candidate = candidate.Where(c => _context.contact_custom_field_values.Any(v => v.contact_id == c.id &&
                            _context.crm_custom_fields.Any(f => f.id == v.field_id && f.client_id == clientId && (f.field_key == fieldName || f.field_name == fieldName)) && v.value != null && v.value.Contains(target)));
                    else if (op == "notEquals")
                        candidate = candidate.Where(c => !_context.contact_custom_field_values.Any(v => v.contact_id == c.id &&
                            _context.crm_custom_fields.Any(f => f.id == v.field_id && f.client_id == clientId && (f.field_key == fieldName || f.field_name == fieldName)) &&
                            (values.Count > 1 ? values.Contains(v.value!) : v.value == target)));
                    else
                        candidate = candidate.Where(c => _context.contact_custom_field_values.Any(v => v.contact_id == c.id &&
                            _context.crm_custom_fields.Any(f => f.id == v.field_id && f.client_id == clientId && (f.field_key == fieldName || f.field_name == fieldName)) &&
                            (values.Count > 1 ? values.Contains(v.value!) : v.value == target)));
                    continue;
                }

                if (string.Equals(field, "unsubscribe", StringComparison.OrdinalIgnoreCase))
                {
                    var values = ViewFilterValues(condition.Value);
                    if (op != "equals" && op != "notEquals") return false;
                    var includesYes = values.Contains("Yes", StringComparer.OrdinalIgnoreCase);
                    var includesNo = values.Contains("No", StringComparer.OrdinalIgnoreCase);
                    var negate = op == "notEquals";
                    candidate = candidate.Where(c =>
                        ((_context.UnsubscribedContacts.Any(u => u.ClientId == clientId && u.Email == c.email) && includesYes) ||
                         (!_context.UnsubscribedContacts.Any(u => u.ClientId == clientId && u.Email == c.email) && includesNo)) != negate);
                    continue;
                }

                candidate = field.ToLowerInvariant() switch
                {
                    "full_name" => ApplyViewStringFilter(candidate, c => c.full_name, condition),
                    "first_name" => ApplyViewStringFilter(candidate, c => c.first_name, condition),
                    "last_name" => ApplyViewStringFilter(candidate, c => c.last_name, condition),
                    "email" => ApplyViewStringFilter(candidate, c => c.email, condition),
                    "website" => ApplyViewStringFilter(candidate, c => c.website, condition),
                    "company_name" => ApplyViewStringFilter(candidate, c => c.company_name, condition),
                    "job_title" => ApplyViewStringFilter(candidate, c => c.job_title, condition),
                    "linkedin_url" => ApplyViewStringFilter(candidate, c => c.linkedin_url, condition),
                    "country_or_address" => ApplyViewStringFilter(candidate, c => c.country_or_address, condition),
                    "companytelephone" => ApplyViewStringFilter(candidate, c => c.CompanyTelephone, condition),
                    "companyemployeecount" => ApplyViewStringFilter(candidate, c => c.CompanyEmployeeCount, condition),
                    "companyindustry" => ApplyViewStringFilter(candidate, c => c.CompanyIndustry, condition),
                    "companylinkedinurl" => ApplyViewStringFilter(candidate, c => c.CompanyLinkedInURL, condition),
                    _ => source
                };
                if (ReferenceEquals(candidate, source) && conditions.Count > 0)
                    return false;
            }

            filtered = candidate;
            return true;
        }

        /// <summary>
        /// The fields the filter panel can ask about, for the in-memory pass.
        /// The properties are named after the field keys the panel sends,
        /// because the shared filter engine resolves a condition by looking for
        /// a property of that name on the row — the inherited correction
        /// counts included.
        /// </summary>
        private sealed class ContactFilterRow : SuggestionCountFields
        {
            public int id { get; set; }
            public string? full_name { get; set; }
            public string? first_name { get; set; }
            public string? last_name { get; set; }
            public string? email { get; set; }
            public string? website { get; set; }
            public string? company_name { get; set; }
            public string? job_title { get; set; }
            public string? linkedin_url { get; set; }
            public string? country_or_address { get; set; }
            public string? CompanyTelephone { get; set; }
            public string? CompanyEmployeeCount { get; set; }
            public string? CompanyIndustry { get; set; }
            public string? CompanyLinkedInURL { get; set; }
            public DateTime created_at { get; set; }
            public DateTime? updated_at { get; set; }
            public DateTime? email_sent_at { get; set; }
            public bool hasLinkedInInfo { get; set; }
            public bool hasWebSearchData { get; set; }
            public bool hasNotes { get; set; }
            public Dictionary<string, object?> customFields { get; set; } =
                new(StringComparer.OrdinalIgnoreCase);
            public int? contactFitConfidence { get; set; }
            public int? dataIntegrityConfidence { get; set; }
            public int? liveContactConfidence { get; set; }
            public int? emailValidityConfidence { get; set; }
            public int? dataEnhancementConfidence { get; set; }
            // The per-criterion half of the two research checks. Sent as
            // strings, so the grid picks them up as columns of their own —
            // which is what the grouped check header shows beneath its score.
            public string? contactFitCompanyVerdict { get; set; }
            public string? contactFitRoleVerdict { get; set; }
            public string? liveContactCompanyVerdict { get; set; }
            public string? liveContactTitleVerdict { get; set; }
            public int? insightsConfidence { get; set; }
            public string? insightsComments { get; set; }
            public DateTime? insightsCheckedAt { get; set; }
            public string? insightsResultJson { get; set; }
            public bool? isVerified { get; set; }
            public DateTime? lastChecked { get; set; }
        }

        /// <summary>
        /// Narrows a contacts query by the filter panel's conditions, for the
        /// list and segment screens.
        ///
        /// The panel used to match the rows the browser was already holding,
        /// which is one page of the list - so a condition that matched contacts
        /// further down the list looked like it matched nothing at all. The
        /// conditions are matched here instead, over every contact the query
        /// covers, by the same two paths a saved view uses: pushed into SQL
        /// where they translate, and otherwise evaluated by the shared
        /// in-memory engine (tracking, Audience Assurance, numeric and date
        /// comparisons, mixed OR). Either way the result is a narrowed query,
        /// so each endpoint keeps its own counting, sorting and paging.
        /// </summary>
        private async Task<(IQueryable<Contact> query, string? error)> ApplyContactPanelFiltersAsync(
            IQueryable<Contact> query,
            string? filtersJson,
            int clientId)
        {
            if (string.IsNullOrWhiteSpace(filtersJson))
                return (query, null);

            FiltersPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<FiltersPayload>(
                    filtersJson,
                    new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                        Converters = { new FlexibleStringConverter() }
                    });
            }
            catch (Exception parseEx)
            {
                // Reported rather than ignored: a filter that quietly does not
                // apply looks exactly like the bug this path exists to fix.
                return (query, $"Invalid filtersJson sent with this request: {parseEx.Message}");
            }

            var trackingError = TrackingFilterHelper.ValidateTrackingFilters(payload);
            if (!string.IsNullOrWhiteSpace(trackingError))
                return (query, trackingError);

            var hasConditions = TrackingFilterHelper.NormalizeGroups(payload)
                .SelectMany(group => group.Conditions ?? new List<FilterConditionDto>())
                .Any(TrackingFilterHelper.IsCompleteCondition);
            if (!hasConditions)
                return (query, null);

            if (TryApplyViewFiltersInDatabase(query, payload, clientId, out var databaseFiltered))
                return (databaseFiltered, null);

            // Described as a query rather than as a list of ids: a list can hold
            // tens of thousands of contacts, and the related rows below are
            // joined against it in the database instead of being asked for by id.
            var contactIdQuery = query.Select(c => c.id);

            var rows = await query
                .Select(c => new ContactFilterRow
                {
                    id = c.id,
                    full_name = c.full_name,
                    first_name = c.first_name,
                    last_name = c.last_name,
                    email = c.email,
                    website = c.website,
                    company_name = c.company_name,
                    job_title = c.job_title,
                    linkedin_url = c.linkedin_url,
                    country_or_address = c.country_or_address,
                    CompanyTelephone = c.CompanyTelephone,
                    CompanyEmployeeCount = c.CompanyEmployeeCount,
                    CompanyIndustry = c.CompanyIndustry,
                    CompanyLinkedInURL = c.CompanyLinkedInURL,
                    created_at = c.created_at,
                    updated_at = c.updated_at,
                    email_sent_at = c.email_sent_at,
                    hasLinkedInInfo = c.linkedIninformation != null && c.linkedIninformation != "",
                    hasWebSearchData = c.web_search_data != null && c.web_search_data != ""
                })
                .ToListAsync();

            if (rows.Count == 0)
                return (query, null);

            var rowsById = rows.ToDictionary(row => row.id);

            var notedIds = (await _context.Notes.AsNoTracking()
                    .Where(note => note.ClientId == clientId && contactIdQuery.Contains(note.ContactId))
                    .Select(note => note.ContactId)
                    .Distinct()
                    .ToListAsync())
                .ToHashSet();

            var customValues = await (
                from value in _context.contact_custom_field_values.AsNoTracking()
                join field in _context.crm_custom_fields.AsNoTracking() on value.field_id equals field.id
                where field.client_id == clientId && contactIdQuery.Contains(value.contact_id)
                select new { value.contact_id, field.field_name, value.value }).ToListAsync();

            // The scores decide which contacts match, so they are needed for
            // every contact the filter considers - only worth loading when a
            // condition actually mentions one.
            var validations = ValidationFilterHelper.UsesValidationFields(payload)
                ? await LoadValidationsAsync(clientId, contactIdQuery)
                : new Dictionary<int, ContactValidation>();

            // Counting a check's corrections means parsing its stored blob per
            // contact, so it happens only for the checks the filter names -
            // none, unless the checks and updates strip is asking.
            var suggestionChecks = ValidationFilterHelper.SuggestionChecksUsed(payload);

            foreach (var row in rows)
            {
                row.hasNotes = notedIds.Contains(row.id);

                validations.TryGetValue(row.id, out var validationRow);
                ValidationFilterHelper.FillSuggestionCounts(row, validationRow, suggestionChecks);

                if (validationRow == null)
                    continue;

                var validation = validationRow;

                row.contactFitConfidence = validation.ContactFitConfidence;
                row.dataIntegrityConfidence = validation.DataIntegrityConfidence;
                row.liveContactConfidence = validation.LiveContactConfidence;
                row.emailValidityConfidence = validation.EmailValidityConfidence;
                row.dataEnhancementConfidence = validation.DataEnhancementConfidence;
                row.contactFitCompanyVerdict = validation.ContactFitCompanyVerdict;
                row.contactFitRoleVerdict = validation.ContactFitRoleVerdict;
                row.liveContactCompanyVerdict = validation.LiveContactCompanyVerdict;
                row.liveContactTitleVerdict = validation.LiveContactTitleVerdict;
                row.insightsConfidence = validation.InsightsConfidence;
                row.insightsComments = validation.InsightsComments;
                row.insightsCheckedAt = validation.InsightsCheckedAt;
                row.insightsResultJson = validation.InsightsResultJson;
                row.isVerified = validation.IsVerified;
                row.lastChecked = new[]
                {
                    validation.ContactFitCheckedAt,
                    validation.DataIntegrityCheckedAt,
                    validation.LiveContactCheckedAt,
                    validation.EmailCheckedAt,
                    validation.DataEnhancementCheckedAt
                }.Where(date => date.HasValue).Max();
            }

            foreach (var value in customValues)
            {
                if (string.IsNullOrWhiteSpace(value.field_name)) continue;
                if (rowsById.TryGetValue(value.contact_id, out var row))
                    row.customFields[value.field_name.Trim()] = value.value;
            }

            var contactIds = rows.Select(row => row.id).ToList();
            var contactEmails = rows
                .Select(row => string.IsNullOrWhiteSpace(row.email) ? "" : row.email.Trim().ToLower())
                .Where(email => email.Length > 0)
                .Distinct()
                .ToList();

            var trackingContext = await TrackingFilterHelper.BuildTrackingFilterContextAsync(
                _context, clientId, payload, contactIds, contactEmails);

            var matchedIds = TrackingFilterHelper.ApplyFilters(
                    rows, payload, trackingContext, await GetClientTimeZoneAsync(clientId))
                .Select(row => row.id)
                .ToList();

            return (query.Where(c => matchedIds.Contains(c.id)), null);
        }

        [HttpPost("custom-field")]
        public async Task<IActionResult> CreateCustomField([FromBody] CreateCustomFieldDto dto)
        {
            var systemGroupKey = dto.SystemGroupKey?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(systemGroupKey) && systemGroupKey != "personal" && systemGroupKey != "company")
                return BadRequest(new { message = "Selected system group is unavailable." });
            if (dto.GroupId.HasValue && systemGroupKey != null)
                return BadRequest(new { message = "Choose one attribute group." });
            if (dto.GroupId.HasValue && !await _context.crm_custom_field_groups.AnyAsync(
                group => group.client_id == dto.ClientId && group.id == dto.GroupId.Value))
                return BadRequest(new { message = "Selected group is unavailable." });

            var lastOrder = await _context.crm_custom_fields
                .Where(existing => existing.client_id == dto.ClientId &&
                    (systemGroupKey != null ? existing.assigned_system_group_key == systemGroupKey :
                     existing.group_id == dto.GroupId && existing.assigned_system_group_key == null))
                .MaxAsync(existing => (long?)existing.sort_order) ?? 0;
            if (systemGroupKey != null) lastOrder = Math.Max(lastOrder, 1024);

            var field = new CrmCustomField
            {
                client_id = dto.ClientId,
                field_name = dto.FieldName,
                field_key = dto.FieldKey,
                field_type = dto.FieldType,
                options_json = dto.OptionsJson,
                group_id = dto.GroupId,
                assigned_system_group_key = systemGroupKey,
                sort_order = lastOrder + 1024,
                created_at = DateTime.UtcNow
            };

            _context.crm_custom_fields.Add(field);
            await _context.SaveChangesAsync();

            return Ok(field);
        }

        [HttpPost("save-custom-value")]
        public async Task<IActionResult> SaveCustomValue([FromBody] SaveCustomFieldValueDto dto)
        {
            var existing = await _context.contact_custom_field_values
                .FirstOrDefaultAsync(x =>
                    x.contact_id == dto.ContactId &&
                    x.field_id == dto.FieldId);

            if (existing != null)
            {
                existing.value = dto.Value;
            }
            else
            {
                var value = new ContactCustomFieldValue
                {
                    client_id = dto.ClientId,
                    contact_id = dto.ContactId,
                    field_id = dto.FieldId,
                    value = dto.Value,
                    created_at = DateTime.UtcNow
                };

                _context.contact_custom_field_values.Add(value);
            }

            await _context.SaveChangesAsync();

            return Ok("Saved successfully");
        }

        [HttpGet("contact-custom-values")]
        public async Task<IActionResult> GetContactCustomValues(int contactId)
        {
            var values = await (
                from v in _context.contact_custom_field_values
                join f in _context.crm_custom_fields
                    on v.field_id equals f.id
                where v.contact_id == contactId
                select new
                {
                    f.field_name,
                    f.field_type,
                    v.value
                }).ToListAsync();

            return Ok(values);
        }


        [HttpGet("custom-fields")]
        public async Task<IActionResult> GetCustomFields(int clientId)
        {
            var fields = await _context.crm_custom_fields
                .Where(x => x.client_id == clientId)
                .ToListAsync();

            return Ok(fields);
        }


        [HttpPost("custom-field-rename")]
        public async Task<IActionResult> UpdateCustomField([FromBody] UpdateCustomFieldDto dto)
        {
            var strategy = _context.Database.CreateExecutionStrategy();

            return await strategy.ExecuteAsync<IActionResult>(async () =>
            {
                await using var transaction = await _context.Database.BeginTransactionAsync();

                try
                {
                    var field = await _context.crm_custom_fields.FindAsync(dto.Id);

                    if (field == null)
                        return NotFound("Field not found");

                    var oldOptions = new List<string>();
                    var newOptions = new List<string>();

                    if (field.field_type == "dropdown" && !string.IsNullOrWhiteSpace(field.options_json))
                    {
                        oldOptions = JsonSerializer.Deserialize<List<string>>(field.options_json)
                            ?? new List<string>();
                    }

                    if (dto.FieldType == "dropdown" && !string.IsNullOrWhiteSpace(dto.OptionsJson))
                    {
                        newOptions = JsonSerializer.Deserialize<List<string>>(dto.OptionsJson)
                            ?? new List<string>();
                    }

                    oldOptions = oldOptions
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Select(x => x.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    newOptions = newOptions
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Select(x => x.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    var optionRenames = dto.OptionRenames ?? new Dictionary<string, string>();

                    if (field.field_type == "dropdown")
                    {
                        foreach (var rename in optionRenames)
                        {
                            var oldValue = rename.Key?.Trim();
                            var newValue = rename.Value?.Trim();

                            if (string.IsNullOrWhiteSpace(oldValue) || string.IsNullOrWhiteSpace(newValue))
                                return BadRequest("Invalid dropdown rename value.");

                            if (!oldOptions.Contains(oldValue, StringComparer.OrdinalIgnoreCase))
                                return BadRequest($"Old option '{oldValue}' does not exist.");

                            if (!newOptions.Contains(newValue, StringComparer.OrdinalIgnoreCase))
                                return BadRequest($"New option '{newValue}' must exist in dropdown options.");

                            var valuesToUpdate = await _context.contact_custom_field_values
                                .Where(v => v.field_id == dto.Id && v.value == oldValue)
                                .ToListAsync();

                            foreach (var value in valuesToUpdate)
                            {
                                value.value = newValue;
                            }
                        }

                        var renamedOldOptions = optionRenames.Keys
                            .Where(x => !string.IsNullOrWhiteSpace(x))
                            .Select(x => x.Trim())
                            .ToList();

                        var removedOptions = oldOptions
                            .Where(oldOption =>
                                !newOptions.Contains(oldOption, StringComparer.OrdinalIgnoreCase) &&
                                !renamedOldOptions.Contains(oldOption, StringComparer.OrdinalIgnoreCase))
                            .ToList();

                        if (removedOptions.Any())
                        {
                            var usedOptions = await _context.contact_custom_field_values
                                .Where(v => v.field_id == dto.Id && removedOptions.Contains(v.value))
                                .Select(v => v.value)
                                .Distinct()
                                .ToListAsync();

                            if (usedOptions.Any())
                            {
                                return BadRequest(new
                                {
                                    message = "Cannot delete option because it is used in contacts",
                                    usedOptions
                                });
                            }
                        }
                    }

                    var previousFieldName = field.field_name;

                    field.field_name = dto.FieldName;
                    field.field_type = dto.FieldType;
                    field.options_json = dto.FieldType == "dropdown"
                        ? JsonSerializer.Serialize(newOptions)
                        : "[]";

                    // The list-view layout stores custom columns under the field name,
                    // so a rename has to carry the saved column across with it.
                    if (!string.Equals(previousFieldName, dto.FieldName, StringComparison.Ordinal))
                    {
                        var layoutRows = await _context.crm_column_preferences
                            .Where(p => p.client_id == field.client_id &&
                                        (p.custom_field_id == field.id ||
                                         p.column_key == previousFieldName ||
                                         p.column_key == dto.FieldName))
                            .ToListAsync();

                        foreach (var scopeRows in layoutRows.GroupBy(p => new { p.scope_type, p.scope_id }))
                        {
                            var rowUnderNewName = scopeRows.FirstOrDefault(p => p.column_key == dto.FieldName);
                            foreach (var row in scopeRows)
                            {
                                // Resolve rename collisions within this layout only.
                                if (rowUnderNewName != null && row != rowUnderNewName)
                                {
                                    _context.crm_column_preferences.Remove(row);
                                    continue;
                                }
                                row.column_key = dto.FieldName;
                                row.label = dto.FieldName;
                                row.custom_field_id = field.id;
                                row.updated_at = DateTime.UtcNow;
                            }
                        }
                    }

                    await _context.SaveChangesAsync();
                    await transaction.CommitAsync();

                    return Ok(field);
                }
                catch (Exception ex)
                {
                    await transaction.RollbackAsync();

                    return BadRequest(new
                    {
                        message = "Failed to update custom field",
                        error = ex.Message
                    });
                }
            });
        }


        [HttpPost("custom-field-delete/{id}")]
        public async Task<IActionResult> DeleteCustomField(int id)
        {
            var field = await _context.crm_custom_fields.FindAsync(id);

            if (field == null)
                return NotFound();

            var values = _context.contact_custom_field_values
                .Where(v => v.field_id == id);

            _context.contact_custom_field_values.RemoveRange(values);
            _context.crm_custom_fields.Remove(field);

            // Drop the column from the saved list-view layout so a deleted
            // attribute cannot linger as a dead column.
            var deadPreferences = _context.crm_column_preferences
                .Where(p => p.client_id == field.client_id &&
                            (p.custom_field_id == id || p.column_key == field.field_name));

            _context.crm_column_preferences.RemoveRange(deadPreferences);

            await _context.SaveChangesAsync();

            return Ok("Field deleted");
        }

        // ===========================================================
        // COLUMN LAYOUT (per client and individual list / segment / view)
        //
        // All operations require a scope. Legacy client-wide rows are retained.
        // The table is a pure store — it does not own the column
        // catalogue. Columns the client has never arranged are simply
        // absent, and the UI appends them after the stored ones.
        // ===========================================================

        private static bool IsValidColumnScope(string? scopeType, int scopeId) =>
            (scopeType == "list" && (scopeId > 0 || scopeId == -1)) ||
            (scopeType == "view" && scopeId == UnsubscribeSystemViewId) ||
            ((scopeType == "segment" || scopeType == "view") && scopeId > 0);

        private async Task<bool> OwnsColumnScope(int clientId, string scopeType, int scopeId) =>
            scopeType switch
            {
                "list" when scopeId == -1 => true, // All contacts is a virtual list.
                "view" when scopeId == UnsubscribeSystemViewId => true,
                "list" => await _context.data_files.AnyAsync(x => x.id == scopeId && x.client_id == clientId),
                "segment" => await _context.segments.AnyAsync(x => x.Id == scopeId && x.ClientId == clientId),
                "view" => await _context.crm_views.AnyAsync(x => x.id == scopeId && x.client_id == clientId),
                _ => false
            };

        [HttpGet("column-preferences")]
        public async Task<IActionResult> GetColumnPreferences([FromQuery] int clientId, [FromQuery] string? scopeType, [FromQuery] int scopeId)
        {
            if (clientId <= 0)
                return BadRequest(new { success = false, message = "clientId must be greater than 0." });
            scopeType = scopeType?.Trim().ToLowerInvariant();
            if (!IsValidColumnScope(scopeType, scopeId))
                return BadRequest(new { success = false, message = "A valid scopeType (list, segment or view) and scopeId are required." });


            try
            {
                if (!await OwnsColumnScope(clientId, scopeType!, scopeId))
                    return NotFound(new { success = false, message = "The column layout scope does not belong to this client." });

                var saved = await _context.crm_column_preferences
                    .AsNoTracking()
                    .Where(p => p.client_id == clientId && p.scope_type == scopeType && p.scope_id == scopeId)
                    .OrderBy(p => p.sort_order)
                    .ThenBy(p => p.id)
                    .ToListAsync();

                // A custom attribute can be removed by another session; never hand
                // back a column that no longer exists.
                var liveCustomFieldIds = await _context.crm_custom_fields
                    .Where(f => f.client_id == clientId)
                    .Select(f => f.id)
                    .ToListAsync();

                var liveCustomFieldIdSet = new HashSet<int>(liveCustomFieldIds);

                var columns = saved
                    .Where(p => !p.custom_field_id.HasValue || liveCustomFieldIdSet.Contains(p.custom_field_id.Value))
                    .Select((p, index) => new ColumnPreferenceDto
                    {
                        ColumnKey = p.column_key,
                        Label = p.label,
                        IsVisible = p.is_visible,
                        SortOrder = index,
                        CustomFieldId = p.custom_field_id,
                        IsCustomField = p.custom_field_id.HasValue
                    })
                    .ToList();

                return Ok(new
                {
                    success = true,
                    hasSavedLayout = columns.Any(),
                    columns
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to load column preferences.",
                    error = ex.Message
                });
            }
        }

        /// <summary>
        /// Replaces only the selected list, segment or view's layout. The position of each entry in
        /// <c>Columns</c> is the column sequence, so a drag-and-drop reorder and a
        /// show/hide toggle both post the same payload.
        /// </summary>
        [HttpPost("column-preferences")]
        public async Task<IActionResult> SaveColumnPreferences([FromBody] SaveColumnPreferencesDto dto)
        {
            if (dto == null || dto.ClientId <= 0)
                return BadRequest(new { success = false, message = "clientId must be greater than 0." });
            dto.ScopeType = dto.ScopeType?.Trim().ToLowerInvariant();

            if (!IsValidColumnScope(dto.ScopeType, dto.ScopeId))
                return BadRequest(new { success = false, message = "A valid scopeType (list, segment or view) and scopeId are required." });


            if (dto.Columns == null)
                return BadRequest(new { success = false, message = "columns is required." });

            if (dto.Columns.Count > 200)
                return BadRequest(new { success = false, message = "A layout cannot hold more than 200 columns." });

            // The selection checkbox is a table control, not a data column.
            var incoming = new List<ColumnPreferenceDto>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var column in dto.Columns)
            {
                var key = column?.ColumnKey?.Trim();

                if (string.IsNullOrWhiteSpace(key)) continue;
                if (string.Equals(key, "checkbox", StringComparison.OrdinalIgnoreCase)) continue;
                if (key.Length > 200)
                    return BadRequest(new { success = false, message = $"Column key '{key}' exceeds 200 characters." });
                if (!seenKeys.Add(key)) continue;

                incoming.Add(new ColumnPreferenceDto
                {
                    ColumnKey = key,
                    Label = string.IsNullOrWhiteSpace(column!.Label) ? null : column.Label.Trim(),
                    IsVisible = column.IsVisible,
                    CustomFieldId = column.CustomFieldId,
                    SortOrder = incoming.Count
                });
            }

            var strategy = _context.Database.CreateExecutionStrategy();

            return await strategy.ExecuteAsync<IActionResult>(async () =>
            {
                await using var transaction = await _context.Database.BeginTransactionAsync();

                try
                {
                    if (!await OwnsColumnScope(dto.ClientId, dto.ScopeType!, dto.ScopeId))
                        return NotFound(new { success = false, message = "The column layout scope does not belong to this client." });

                    // Only accept custom-field ids that belong to this client.
                    var ownedCustomFieldIds = await _context.crm_custom_fields
                        .Where(f => f.client_id == dto.ClientId)
                        .Select(f => f.id)
                        .ToListAsync();

                    var ownedCustomFieldIdSet = new HashSet<int>(ownedCustomFieldIds);

                    var existing = await _context.crm_column_preferences
                        .Where(p => p.client_id == dto.ClientId && p.scope_type == dto.ScopeType && p.scope_id == dto.ScopeId)
                        .ToListAsync();

                    var existingByKey = existing.ToDictionary(
                        p => p.column_key,
                        p => p,
                        StringComparer.OrdinalIgnoreCase);

                    var now = DateTime.UtcNow;

                    foreach (var column in incoming)
                    {
                        var customFieldId = column.CustomFieldId.HasValue &&
                                            ownedCustomFieldIdSet.Contains(column.CustomFieldId.Value)
                            ? column.CustomFieldId
                            : null;

                        if (existingByKey.TryGetValue(column.ColumnKey, out var row))
                        {
                            row.label = column.Label ?? row.label;
                            row.is_visible = column.IsVisible;
                            row.sort_order = column.SortOrder;
                            row.custom_field_id = customFieldId;
                            row.updated_at = now;
                        }
                        else
                        {
                            _context.crm_column_preferences.Add(new CrmColumnPreference
                            {
                                client_id = dto.ClientId,
                                scope_type = dto.ScopeType!,
                                scope_id = dto.ScopeId,
                                column_key = column.ColumnKey,
                                label = column.Label,
                                is_visible = column.IsVisible,
                                sort_order = column.SortOrder,
                                custom_field_id = customFieldId,
                                created_at = now
                            });
                        }
                    }

                    // Anything the client no longer knows about drops out of the layout.
                    var removed = existing.Where(p => !seenKeys.Contains(p.column_key)).ToList();

                    if (removed.Any())
                        _context.crm_column_preferences.RemoveRange(removed);

                    await _context.SaveChangesAsync();
                    await transaction.CommitAsync();

                    return Ok(new
                    {
                        success = true,
                        message = "Column layout saved successfully.",
                        columnCount = incoming.Count,
                        columns = incoming.Select(c => new ColumnPreferenceDto
                        {
                            ColumnKey = c.ColumnKey,
                            Label = c.Label,
                            IsVisible = c.IsVisible,
                            SortOrder = c.SortOrder,
                            CustomFieldId = c.CustomFieldId,
                            IsCustomField = c.CustomFieldId.HasValue
                        })
                    });
                }
                catch (Exception ex)
                {
                    await transaction.RollbackAsync();

                    return BadRequest(new
                    {
                        success = false,
                        message = "Failed to save column layout.",
                        error = ex.InnerException?.Message ?? ex.Message
                    });
                }
            });
        }

        /// <summary>Clears the stored layout so the client falls back to UI defaults.</summary>
        [HttpPost("column-preferences/reset")]
        public async Task<IActionResult> ResetColumnPreferences([FromQuery] int clientId, [FromQuery] string? scopeType, [FromQuery] int scopeId)
        {
            if (clientId <= 0)
                return BadRequest(new { success = false, message = "clientId must be greater than 0." });
            scopeType = scopeType?.Trim().ToLowerInvariant();
            if (!IsValidColumnScope(scopeType, scopeId))
                return BadRequest(new { success = false, message = "A valid scopeType (list, segment or view) and scopeId are required." });


            try
            {
                if (!await OwnsColumnScope(clientId, scopeType!, scopeId))
                    return NotFound(new { success = false, message = "The column layout scope does not belong to this client." });

                var rows = await _context.crm_column_preferences
                    .Where(p => p.client_id == clientId && p.scope_type == scopeType && p.scope_id == scopeId)
                    .ToListAsync();

                if (rows.Any())
                {
                    _context.crm_column_preferences.RemoveRange(rows);
                    await _context.SaveChangesAsync();
                }

                return Ok(new
                {
                    success = true,
                    message = "Column layout reset to defaults.",
                    removedCount = rows.Count
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to reset column layout.",
                    error = ex.Message
                });
            }
        }

        [HttpPost("uploadcontacts")]
        public async Task<IActionResult> UploadContacts([FromBody] DataFileWithContactsDto request)
        {
            var strategy = _context.Database.CreateExecutionStrategy();

            return await strategy.ExecuteAsync<IActionResult>(async () =>
            {
                await using var transaction = await _context.Database.BeginTransactionAsync();

                try
                {
                    if (request.clientId <= 0)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "clientId is required"
                        });
                    }

                    if (request.contacts == null || !request.contacts.Any())
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = "No valid contacts found to upload"
                        });
                    }

                    var clientDataFileIds = await _context.data_files
                        .Where(df => df.client_id == request.clientId)
                        .Select(df => df.id)
                        .ToListAsync();

                    var existingEmails = await _context.contacts
                        .Where(c => c.DataFileId.HasValue &&
                                    clientDataFileIds.Contains(c.DataFileId.Value) &&
                                    c.email != null && c.email != "")
                        .Select(c => c.email!.Trim().ToLower())
                        .Distinct()
                        .ToListAsync();

                    var existingEmailSet = existingEmails.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var incomingEmailSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var acceptedContactDtos = new List<ContactDto>();
                    var skippedContacts = new List<object>();

                    for (var index = 0; index < request.contacts.Count; index++)
                    {
                        var candidate = request.contacts[index];
                        var normalizedEmail = candidate.email?.Trim().ToLowerInvariant();
                        var hasEmail = !string.IsNullOrWhiteSpace(normalizedEmail) &&
                            System.Text.RegularExpressions.Regex.IsMatch(normalizedEmail, @"^[^\s@]+@[^\s@]+\.[^\s@]+$");

                        // Only valid email addresses identify duplicate contacts. Blank or
                        // malformed addresses do not cause an imported row to be skipped.
                        if (hasEmail && existingEmailSet.Contains(normalizedEmail!))
                        {
                            skippedContacts.Add(new
                            {
                                rowNumber = candidate.sourceRowNumber ?? index + 2,
                                email = candidate.email,
                                fullName = candidate.fullName,
                                reason = "Email already exists in this client's contacts"
                            });
                            continue;
                        }

                        if (hasEmail && !incomingEmailSet.Add(normalizedEmail!))
                        {
                            skippedContacts.Add(new
                            {
                                rowNumber = candidate.sourceRowNumber ?? index + 2,
                                email = candidate.email,
                                fullName = candidate.fullName,
                                reason = "Duplicate email in the imported file"
                            });
                            continue;
                        }

                        acceptedContactDtos.Add(candidate);
                    }

                    if (!acceptedContactDtos.Any())
                    {
                        return Ok(new
                        {
                            success = true,
                            message = "No contacts were imported because all email addresses were duplicates",
                            dataFileId = (int?)null,
                            contactCount = 0,
                            skippedCount = skippedContacts.Count,
                            skippedContacts
                        });
                    }

                    var dataFile = new DataFile
                    {
                        client_id = request.clientId,
                        name = request.name,
                        data_file_name = request.dataFileName,
                        description = request.description,
                        created_at = DateTime.UtcNow
                    };

                    _context.data_files.Add(dataFile);
                    await _context.SaveChangesAsync(); // important: creates dataFile.id

                    var customFieldMap = await _context.crm_custom_fields
                        .Where(f => f.client_id == request.clientId)
                        .ToDictionaryAsync(f => f.field_name.ToLower(), f => f.id);

                    var contacts = new List<Contact>();

                    foreach (var c in acceptedContactDtos)
                    {
                        var firstName = c.firstName?.Trim();
                        var lastName = c.lastName?.Trim();

                        if (string.IsNullOrEmpty(firstName) && !string.IsNullOrWhiteSpace(c.fullName))
                        {
                            var parts = c.fullName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            firstName = parts.FirstOrDefault();
                            lastName = parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : "";
                        }

                        var fullName = !string.IsNullOrWhiteSpace(c.fullName)
                            ? c.fullName.Trim()
                            : $"{firstName} {lastName}".Trim();

                        if (string.IsNullOrWhiteSpace(fullName))
                            fullName = c.email?.Trim() ?? "Unknown";

                        contacts.Add(new Contact
                        {
                            DataFileId = dataFile.id,
                            first_name = firstName,
                            last_name = lastName,
                            full_name = fullName,
                            email = string.IsNullOrWhiteSpace(c.email) ? null : c.email.Trim(),
                            website = c.website,
                            company_name = c.companyName,
                            job_title = c.jobTitle,
                            linkedin_url = c.linkedInUrl,
                            country_or_address = c.countryOrAddress,
                            email_subject = c.emailSubject,
                            email_body = c.emailBody,
                            CompanyTelephone = c.CompanyTelephone,
                            CompanyEmployeeCount = c.CompanyEmployeeCount,
                            CompanyIndustry = c.CompanyIndustry,
                            CompanyLinkedInURL = c.CompanyLinkedInURL,
                            linkedIninformation = c.linkedIninformation,
                            created_at = DateTime.UtcNow
                        });
                    }

                    _context.contacts.AddRange(contacts);
                    await _context.SaveChangesAsync(); // important: creates contact ids

                    var customValues = new List<ContactCustomFieldValue>();

                    for (int i = 0; i < contacts.Count; i++)
                    {
                        var contact = contacts[i];
                        var dto = acceptedContactDtos[i];

                        if (dto.customFields == null) continue;

                        foreach (var field in dto.customFields)
                        {
                            if (string.IsNullOrWhiteSpace(field.Value)) continue;

                            if (!customFieldMap.TryGetValue(field.Key.ToLower(), out var fieldId))
                                continue;

                            customValues.Add(new ContactCustomFieldValue
                            {
                                client_id = request.clientId,
                                contact_id = contact.id,
                                field_id = fieldId,
                                value = field.Value,
                                created_at = DateTime.UtcNow
                            });
                        }
                    }

                    if (customValues.Any())
                    {
                        _context.contact_custom_field_values.AddRange(customValues);
                        await _context.SaveChangesAsync();
                    }

                    await transaction.CommitAsync();

                    return Ok(new
                    {
                        success = true,
                        message = "Contacts uploaded successfully",
                        dataFileId = dataFile.id,
                        contactCount = contacts.Count,
                        skippedCount = skippedContacts.Count,
                        skippedContacts
                    });
                }
                catch (Exception ex)
                {
                    await transaction.RollbackAsync();

                    return BadRequest(new
                    {
                        success = false,
                        message = "Upload failed",
                        error = ex.InnerException?.Message ?? ex.Message
                    });
                }
            });
        }

        [HttpPost("add-single-contact")]
        public async Task<IActionResult> AddSingleContact([FromQuery] int DataFileId, ContactDto request)
        {
            try
            {
                if (request.clientId <= 0)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "A valid clientId is required"
                    });
                }

                // The address is optional: a contact can be added from a LinkedIn
                // profile alone and have its address discovered later. Something
                // still has to identify the person.
                if (string.IsNullOrWhiteSpace(request.email) &&
                    string.IsNullOrWhiteSpace(request.fullName) &&
                    string.IsNullOrWhiteSpace(request.firstName) &&
                    string.IsNullOrWhiteSpace(request.lastName) &&
                    string.IsNullOrWhiteSpace(request.linkedInUrl))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Add an email, a name or a LinkedIn URL for this contact"
                    });
                }

                // Only addresses can collide, so a contact without one skips the
                // duplicate check rather than matching every other blank.
                if (!string.IsNullOrWhiteSpace(request.email))
                {
                    var normalizedEmail = request.email.Trim().ToLowerInvariant();
                    var duplicateContact = await (
                        from existingContactRow in _context.contacts
                        join file in _context.data_files on existingContactRow.DataFileId equals (int?)file.id
                        where file.client_id == request.clientId &&
                              existingContactRow.email != null &&
                              existingContactRow.email.Trim().ToLower() == normalizedEmail
                        select new { existingContactRow.id, existingContactRow.DataFileId }
                    ).FirstOrDefaultAsync();

                    if (duplicateContact != null)
                    {
                        return Conflict(new
                        {
                            success = false,
                            code = "DUPLICATE_EMAIL",
                            message = "A contact with this email address already exists",
                            email = request.email.Trim(),
                            contactId = duplicateContact.id,
                            dataFileId = duplicateContact.DataFileId
                        });
                    }
                }

                DataFile dataFile = null;

                // CASE 1: Create/find manual DataFile
                if (DataFileId <= 0)
                {
                    dataFile = await _context.data_files
                        .FirstOrDefaultAsync(df =>
                            df.client_id == request.clientId &&
                            df.name == "All manually added contacts");

                    if (dataFile == null)
                    {
                        dataFile = new DataFile
                        {
                            client_id = request.clientId,
                            name = "All manually added contacts",
                            data_file_name = "All manually added contacts",
                            created_at = DateTime.UtcNow
                        };

                        _context.data_files.Add(dataFile);
                        await _context.SaveChangesAsync(); // safe
                    }

                    DataFileId = dataFile.id;
                }
                else
                {
                    dataFile = await _context.data_files
                        .FirstOrDefaultAsync(df =>
                            df.id == DataFileId &&
                            df.client_id == request.clientId);

                    if (dataFile == null)
                    {
                        return NotFound(new
                        {
                            success = false,
                            message = "DataFile not found"
                        });
                    }
                }

                // NAME HANDLING
                var firstName = request.firstName?.Trim();
                var lastName = request.lastName?.Trim();

                if (string.IsNullOrEmpty(firstName) && !string.IsNullOrWhiteSpace(request.fullName))
                {
                    var parts = request.fullName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    firstName = parts.FirstOrDefault();
                    lastName = parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : "";
                }

                var fullName = !string.IsNullOrWhiteSpace(request.fullName)
                    ? request.fullName.Trim()
                    : $"{firstName} {lastName}".Trim();

                if (string.IsNullOrWhiteSpace(fullName))
                {
                    fullName = !string.IsNullOrWhiteSpace(request.email) ? request.email : "Unknown";
                }

                // CREATE CONTACT
                var contact = new Contact
                {
                    DataFileId = DataFileId,
                    first_name = firstName,
                    last_name = lastName,
                    full_name = fullName,
                    email = string.IsNullOrWhiteSpace(request.email) ? null : request.email.Trim(),
                    website = request.website,
                    company_name = request.companyName,
                    job_title = request.jobTitle,
                    linkedin_url = request.linkedInUrl,
                    country_or_address = request.countryOrAddress,
                    email_subject = request.emailSubject,
                    email_body = request.emailBody,
                    CompanyTelephone = request.CompanyTelephone,
                    CompanyEmployeeCount = request.CompanyEmployeeCount,
                    CompanyIndustry = request.CompanyIndustry,
                    CompanyLinkedInURL = request.CompanyLinkedInURL,
                    linkedIninformation = request.linkedIninformation,
                    created_at = DateTime.UtcNow
                };

                _context.contacts.Add(contact);
                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = "Contact added successfully",
                    dataFileId = DataFileId,
                    contactId = contact.id
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Failed to add contact",
                    error = ex.InnerException?.Message ?? ex.Message
                });
            }
        }


        [HttpPost]
        [Route("update-contact")]
        public async Task<IActionResult> UpdateContact([FromQuery] int id, [FromBody] ContactDto model)
        {
            try
            {
                var contact = await _context.contacts
                    .FirstOrDefaultAsync(x => x.id == id);

                if (contact == null)
                {
                    return NotFound(new { message = "Contact not found" });
                }

                // ✅ NAME HANDLING (IMPORTANT)
                var firstName = model.firstName?.Trim();
                var lastName = model.lastName?.Trim();

                // Auto split if only fullName is provided
                if (string.IsNullOrEmpty(firstName) && !string.IsNullOrWhiteSpace(model.fullName))
                {
                    var parts = model.fullName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    firstName = parts.FirstOrDefault();
                    lastName = parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : "";
                }

                // Build full name
                var fullName = !string.IsNullOrWhiteSpace(model.fullName)
                    ? model.fullName.Trim()
                    : $"{firstName} {lastName}".Trim();

                // Final fallback
                if (string.IsNullOrWhiteSpace(fullName))
                {
                    fullName = !string.IsNullOrWhiteSpace(model.email) ? model.email : "Unknown";
                }

                // 🔹 Update base fields
                contact.first_name = firstName;
                contact.last_name = lastName;
                contact.full_name = fullName;

                contact.email = string.IsNullOrWhiteSpace(model.email) ? null : model.email.Trim();
                contact.job_title = model.jobTitle;
                contact.website = model.website;
                contact.linkedin_url = model.linkedInUrl;
                contact.company_name = model.companyName;
                contact.country_or_address = model.countryOrAddress;
                //contact.email_subject = model.emailSubject;
                //contact.email_body = model.emailBody;
                contact.CompanyTelephone = model.CompanyTelephone;
                contact.CompanyLinkedInURL = model.CompanyLinkedInURL;
                contact.CompanyIndustry = model.CompanyIndustry;
                contact.CompanyEmployeeCount = model.CompanyEmployeeCount;
                contact.updated_at = DateTime.UtcNow;

                await _context.SaveChangesAsync();

                // ===============================
                // CUSTOM FIELD SAVE / UPDATE
                // ===============================

                if (model.customFields != null && model.customFields.Any())
                {
                    var fieldDefs = await _context.crm_custom_fields
                        .Where(f => f.client_id == model.clientId)
                        .ToDictionaryAsync(f => f.field_name, f => f);

                    var existingValues = await _context.contact_custom_field_values
                        .Where(v => v.contact_id == id)
                        .ToListAsync();

                    foreach (var field in model.customFields)
                    {
                        if (!fieldDefs.TryGetValue(field.Key, out var fieldDef))
                            continue;

                        var value = field.Value?.ToString();

                        var existing = existingValues
                            .FirstOrDefault(v => v.field_id == fieldDef.id);

                        if (existing != null)
                        {
                            existing.value = value;
                        }
                        else
                        {
                            _context.contact_custom_field_values.Add(
                                new ContactCustomFieldValue
                                {
                                    contact_id = id,
                                    client_id = model.clientId,
                                    field_id = fieldDef.id,
                                    value = value,
                                    created_at = DateTime.UtcNow
                                });
                        }
                    }

                    await _context.SaveChangesAsync();
                }

                return Ok(new { message = "Contact updated successfully" });
            }
            catch (Exception ex)
            {
                return BadRequest(new { error = ex.Message });
            }
        }
        [HttpPost]
        [Route("Update-linkedIninformation")]
        public async Task<IActionResult> UpdateNotes([FromQuery] int contactid, [FromBody] string linkedIninformation)
        {
            try
            {
                var contact = await _context.contacts
                    .FirstOrDefaultAsync(x => x.id == contactid);

                if (contact == null)
                {
                    return NotFound(new { message = "Contact not found" });
                }

                // Update fields
                contact.linkedIninformation = linkedIninformation;
                contact.updated_at = DateTime.UtcNow;

                await _context.SaveChangesAsync();

                return Ok(new { message = "Notes updated successfully" });
            }
            catch (Exception ex)
            {
                return BadRequest(new { error = ex.Message });
            }
        }

        [HttpGet]
        public async Task<IActionResult> GetContacts([FromQuery] int? dataFileId)
        {
            var contacts = await _contactRepository.GetContactsAsync(dataFileId);
            return Ok(contacts);
        }
        [HttpGet("Singel-contact")]
        public async Task<IActionResult> GetContactWithNext([FromQuery] int dataFileId, [FromQuery] int? contactId = null)
        {
            if (dataFileId == 0)
                return BadRequest("dataFileId is required.");

            var result = await _contactRepository.GetContactWithNextAsync(dataFileId, contactId);

            if (result == null)
                return NotFound("Contact not found.");

            return Ok(result);
        }

        [HttpPost("delete-contacts-and-file")]
        public async Task<IActionResult> DeleteContactsAndFile([FromQuery] int clientId, [FromQuery] int dataFileId)
        {
            try
            {
                var dataFile = await _context.data_files
                    .FirstOrDefaultAsync(df => df.id == dataFileId && df.client_id == clientId);

                if (dataFile == null)
                {
                    return NotFound("Data file not found for the given client.");
                }

                if (await _context.website_api_keys.AnyAsync(item => item.data_file_id == dataFileId))
                    return Conflict(new { message = "Website contact lists cannot be deleted." });

                // 1️⃣ Delete custom field values first
                await _context.Database.ExecuteSqlInterpolatedAsync($@"
            DELETE ccfv
            FROM contact_custom_field_values ccfv
            INNER JOIN contacts c ON c.id = ccfv.contact_id
            WHERE c.data_file_id = {dataFileId}
        ");

                // 2️⃣ Delete contacts
                int deletedContacts = await _context.Database.ExecuteSqlInterpolatedAsync($@"
            DELETE FROM contacts
            WHERE data_file_id = {dataFileId}
        ");

                // 3️⃣ Delete data file
                await _context.favorite_collections.Where(item =>
                    item.client_id == clientId && item.item_type == "list" && item.item_id == dataFileId)
                    .ExecuteDeleteAsync();
                _context.data_files.Remove(dataFile);
                await _context.SaveChangesAsync();

                return Ok(new
                {
                    Message = $"Deleted {deletedContacts} contacts and data file ID {dataFileId} successfully."
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    Message = "Internal server error",
                    Error = ex.Message
                });
            }
        }

        [HttpGet("contacts/by-client-datafile")]
        public async Task<IActionResult> GetContactsByClientAndDataFileId([FromQuery] ContactFilterDto request)
        {
            if (request.ClientId <= 0 || request.DataFileId <= 0)
                return BadRequest("Both clientId and dataFileId must be greater than 0.");

            var dataFileExists = await _context.data_files
                .AnyAsync(df => df.id == request.DataFileId && df.client_id == request.ClientId);

            if (!dataFileExists)
                return NotFound("No data file found for this client.");

            // Base query
            var query = _context.contacts
                .Where(c => c.DataFileId == request.DataFileId &&
                    !_context.UnsubscribedContacts
                        .Any(uc => uc.ClientId == request.ClientId && uc.Email == c.email));

            // ✅ Filter: Not Krafted
            if (request.NotKrafted)
            {
                query = query.Where(c => c.updated_at == null);
            }

            // ✅ Filter: Krafted but Not Sent
            if (request.KraftedNotSent)
            {
                query = query.Where(c => c.updated_at != null && c.email_sent_at == null);
            }

            var contacts = await query
                .OrderBy(c => c.id)
                .ToListAsync();

            var result = new List<object>();

            foreach (var c in contacts)
            {
                string finalEmailBody = c.email_body;

                if (request.IsFollowUp)
                {
                    if (c.updated_at < c.email_sent_at)
                    {
                        finalEmailBody = "You have not krafted any email after sending the last email. Please kraft to continue.";
                    }

                    string oldThread = await _contactRepository
                        .BuildEmailThreadAsync(request.ClientId, request.DataFileId, c.id, null);

                    finalEmailBody = $@"{finalEmailBody}

                    {oldThread}";
                }

                result.Add(new
                {
                    c.id,
                    c.full_name,
                    c.first_name,
                    c.last_name,
                    c.email,
                    c.website,
                    c.company_name,
                    c.job_title,
                    c.linkedin_url,
                    c.country_or_address,
                    c.email_subject,
                    email_body = finalEmailBody,
                    c.email_highlights,
                    c.created_at,
                    c.updated_at,
                    c.email_sent_at,
                    c.CompanyTelephone,
                    c.CompanyEmployeeCount,
                    c.CompanyIndustry,
                    c.CompanyLinkedInURL,
                    hasLinkedInInfo = c.linkedIninformation != null && c.linkedIninformation != "",
                    hasWebSearchData = c.web_search_data != null && c.web_search_data != ""
                });
            }

            return Ok(new
            {
                contactCount = result.Count,
                contacts = result
            });
        }

        [HttpGet("contacts/List-by-CleinteId")]
        [HttpGet("contacts/List-by-ClientId")]
        [HttpPost("contacts/List-by-CleinteId")]
        [HttpPost("contacts/List-by-ClientId")]
        public async Task<IActionResult> GetContactsByClientAndDataFileIdList(
            [FromQuery] int clientId,
            [FromQuery] int dataFileId,
            [FromQuery] int pageNumber = 1,
            [FromQuery] int pageSize = 0,
            [FromQuery] string? search = null,
            [FromQuery] string? sortBy = null,
            [FromQuery] string? sortDirection = null,
            // The filter panel's conditions, matched over the whole list here
            // rather than over the page the browser is holding.
            [FromQuery] string? filtersJson = null,
            // Sent in the body by the filter panel; see ContactFilterBody.
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ContactFilterBody? filterBody = null)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filtersJson))
                    filtersJson = filterBody?.FiltersJson;

                if (clientId <= 0 || dataFileId <= 0)
                    return BadRequest(new
                    {
                        success = false,
                        message = "Both clientId and dataFileId must be greater than 0."
                    });

                pageNumber = Math.Max(1, pageNumber);
                pageSize = Math.Max(0, Math.Min(pageSize, 200));

                var contactsQuery =
                    from contact in _context.contacts.AsNoTracking()
                    join dataFile in _context.data_files.AsNoTracking()
                        on contact.DataFileId.Value equals dataFile.id
                    where dataFile.id == dataFileId && dataFile.client_id == clientId
                    select contact;

                if (!string.IsNullOrWhiteSpace(search))
                {
                    var searchPattern = $"%{search.Trim()}%";
                    contactsQuery = contactsQuery.Where(c =>
                        (c.full_name != null && EF.Functions.Like(c.full_name, searchPattern)) ||
                        (c.first_name != null && EF.Functions.Like(c.first_name, searchPattern)) ||
                        (c.last_name != null && EF.Functions.Like(c.last_name, searchPattern)) ||
                        (c.email != null && EF.Functions.Like(c.email, searchPattern)) ||
                        (c.company_name != null && EF.Functions.Like(c.company_name, searchPattern)) ||
                        (c.job_title != null && EF.Functions.Like(c.job_title, searchPattern)) ||
                        (c.country_or_address != null && EF.Functions.Like(c.country_or_address, searchPattern)));
                }

                var (filteredQuery, filterError) = await ApplyContactPanelFiltersAsync(
                    contactsQuery, filtersJson, clientId);
                if (filterError != null)
                    return BadRequest(new { success = false, message = filterError });
                contactsQuery = filteredQuery;

                var contactCount = await contactsQuery.CountAsync();
                if (contactCount == 0)
                {
                    var dataFileExists = await _context.data_files
                        .AsNoTracking()
                        .AnyAsync(df => df.id == dataFileId && df.client_id == clientId);

                    if (!dataFileExists)
                        return NotFound(new
                        {
                            success = false,
                            message = "No data file found for this client."
                        });
                }

                var pagedContactsQuery = (await SortContactsAsync(contactsQuery, clientId, sortBy, sortDirection)).AsQueryable();
                if (pageSize > 0)
                {
                    pagedContactsQuery = pagedContactsQuery
                        .Skip((pageNumber - 1) * pageSize)
                        .Take(pageSize);
                }

                var contactsRaw = await pagedContactsQuery
                    .Select(c => new
                    {
                        c.id,
                        c.full_name,
                        c.first_name,
                        c.last_name,
                        c.email,
                        c.website,
                        c.company_name,
                        c.job_title,
                        c.linkedin_url,
                        c.country_or_address,
                        c.email_subject,
                        c.created_at,
                        c.updated_at,
                        c.email_sent_at,
                        c.CompanyTelephone,
                        c.CompanyEmployeeCount,
                        c.CompanyIndustry,
                        c.CompanyLinkedInURL,
                        hasLinkedInInfo = c.linkedIninformation != null && c.linkedIninformation != "",
                        hasWebSearchData = c.web_search_data != null && c.web_search_data != "",
                        hasNotes = _context.Notes.Any(n =>
                            n.ClientId == clientId && n.ContactId == c.id),
                        isUnsubscribed = c.email != null && _context.UnsubscribedContacts.Any(u =>
                            u.ClientId == clientId && u.Email == c.email),
                        validationRow = _context.contact_validations
                            .AsNoTracking()
                            .FirstOrDefault(v => v.ClientId == clientId && v.ContactId == c.id)
                    })
                    .ToListAsync();

                if (!contactsRaw.Any())
                {
                    return Ok(new
                    {
                        success = true,
                        contactCount,
                        pageNumber,
                        pageSize,
                        totalPages = pageSize > 0 ? (int)Math.Ceiling(contactCount / (double)pageSize) : 1,
                        contacts = new List<object>()
                    });
                }

                var contactIds = contactsRaw.Select(c => c.id).ToList();
                var customValues = await (
                    from v in _context.contact_custom_field_values
                    join f in _context.crm_custom_fields
                        on v.field_id equals f.id
                    where contactIds.Contains(v.contact_id) && f.client_id == clientId
                    select new
                    {
                        v.contact_id,
                        f.field_name,
                        v.value
                    }
                ).ToListAsync();

                var customFieldsByContact = customValues
                    .GroupBy(x => x.contact_id)
                    .ToDictionary(
                        g => g.Key,
                        g => g
                            .Where(x => !string.IsNullOrWhiteSpace(x.field_name))
                            .GroupBy(x => x.field_name.Trim(), StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(
                                x => x.Key,
                                x => x.Last().value,
                                StringComparer.OrdinalIgnoreCase
                            )
                    );

                var originalValuesByContact = await LoadOriginalValuesAsync(clientId, contactIds);

                // Described as a query, not as the id list above: a data file
                // can hold tens of thousands of contacts.
                var contacts = contactsRaw
                    .Select(c => new
                    {
                        c.id,
                        c.full_name,
                        c.first_name,
                        c.last_name,
                        c.email,
                        c.website,
                        c.company_name,
                        c.job_title,
                        c.linkedin_url,
                        c.country_or_address,
                        c.email_subject,
                        c.created_at,
                        c.updated_at,
                        c.email_sent_at,
                        c.CompanyTelephone,
                        c.CompanyEmployeeCount,
                        c.CompanyIndustry,
                        c.CompanyLinkedInURL,
                        c.hasLinkedInInfo,
                        c.hasWebSearchData,
                        c.hasNotes,
                        unsubscribe = c.isUnsubscribed ? "Yes" : "No",
                        customFields = customFieldsByContact.TryGetValue(c.id, out var fields)
                            ? fields
                            : new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase),
                        // What each column held before enrichment replaced it,
                        // keyed by the heading the grid will show it under. The
                        // grid builds its columns from whatever keys a row
                        // carries and flattens nested objects, so this needs no
                        // schema on the browser side - and because the headings
                        // are not in the default visible set, they arrive
                        // hidden and tickable rather than widening the grid for
                        // everyone.
                        originalValues = originalValuesByContact.TryGetValue(c.id, out var originals)
                            ? originals
                            : ContactOriginalValues.Empty(),
                        validation = ValidationColumnsFor(c.validationRow)
                    })
                    .ToList();


                return Ok(new
                {
                    success = true,
                    contactCount,
                    pageNumber,
                    pageSize,
                    totalPages = pageSize > 0 ? (int)Math.Ceiling(contactCount / (double)pageSize) : 1,
                    contacts
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An unexpected server error occurred.",
                    error = ex.Message
                });
            }
        }

        [HttpPost("update-datafile")]
        public async Task<IActionResult> UpdateDataFileById([FromQuery] int id, [FromQuery] string name, [FromQuery] string description, [FromQuery] string dataFileName)
        {
            if (id == 0)
                return BadRequest("Invalid id");

            var dataFile = await _context.data_files
                .FirstOrDefaultAsync(d => d.id == id);

            if (dataFile == null)
                return NotFound("Data file not found");

            if (await _context.website_api_keys.AnyAsync(item => item.data_file_id == id))
                return Conflict(new { message = "Website contact lists cannot be edited." });

            dataFile.name = name;
            dataFile.description = description;
            dataFile.data_file_name = dataFileName;
            dataFile.updated_at = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            return Ok("Data file updated successfully");
        }



        [HttpPost("contacts/update-email")]
        public async Task<IActionResult> UpdateContactEmail([FromBody] ContactEmailUpdateDto request)
        {
            if (request.ClientId <= 0 || request.ContactId <= 0)
                return BadRequest("ClientId and ContactId are required.");

            // Verify contact belongs to the client
            var contact = await _context.contacts
                .Include(c => c.data_file)
                .FirstOrDefaultAsync(c => c.id == request.ContactId && c.data_file.client_id == request.ClientId);

            if (contact == null)
                return NotFound("Contact not found for this client.");

            // Update fields if provided
            if (!string.IsNullOrWhiteSpace(request.EmailSubject))
                contact.email_subject = request.EmailSubject;

            if (!string.IsNullOrWhiteSpace(request.EmailBody))
                contact.email_body = request.EmailBody;

            // Null means "leave the stored highlights alone", which is what an
            // ordinary draft save wants. An empty string is a deliberate clear:
            // the caller is saving a body whose wording no highlight describes.
            if (request.EmailHighlights != null)
                contact.email_highlights = request.EmailHighlights.Length == 0
                    ? null
                    : request.EmailHighlights;

            contact.updated_at = DateTime.UtcNow;

            // 🧠 Deduct credit only from FinalUserCredit when GPTGenerate = true
            if (request.GPTGenerate == true)
            {
                await _contactRepository.CreditDeduction(request.ClientId);
                await _contactRepository.SaveKraftHistoryAsync(request.ContactId, request.ClientId, request.campaignId, request.blueprintId, "Kraft");
            }

            await _context.SaveChangesAsync();

            return Ok(new
            {
                success = true,
                message = "Contact email subject/body updated successfully.",
                contactId = contact.id
            });
        }

        [HttpGet("datafile-byclientid")]
        public async Task<IActionResult> GetDataFilesByClientId(int clientId)
        {
            try
            {
                var result = await _context.data_files
                    .Where(x => x.client_id == clientId)
                    .Select(x => new
                    {
                        x.id,
                        x.client_id,
                        x.name,
                        x.data_file_name,
                        x.description,
                        x.created_at,
                        x.updated_at,
                        x.category_id,
                        isWebsiteContactList = _context.website_api_keys
                            .Any(item => item.data_file_id == x.id),

                        // 👇 Only contact count
                        contactCount = _context.contacts
                            .Count(c => c.DataFileId == x.id)
                    })
                    .ToListAsync();

                return Ok(result);
            }
            catch (Exception ex)
            {
                return BadRequest("Error: " + ex.Message);
            }
        }

        [HttpGet("getlogs")]
        public async Task<IActionResult> GetLogs([FromQuery] int clientId,[FromQuery] int? campaignId = null,[FromQuery] DateTime? startDate = null,[FromQuery] DateTime? endDate = null,[FromQuery] int? pageNumber = null,[FromQuery] int pageSize = 10,[FromQuery] string? search = null,[FromQuery] int? outboxId = null)
        {
            var endDateInclusive = endDate?.Date.AddDays(1).AddTicks(-1);

            var logsQuery = (
                from log in _context.EmailLogs
                join contact in _context.contacts
                on log.ContactId equals contact.id into contactGroup
                from contact in contactGroup.DefaultIfEmpty()
                where log.ClientId == clientId
                   && (!campaignId.HasValue || log.CampaignId == campaignId.Value)
                   && (!outboxId.HasValue || log.outboxid == outboxId.Value)
                   && (!startDate.HasValue || log.SentAt >= startDate.Value.Date)
                   && (!endDateInclusive.HasValue || log.SentAt <= endDateInclusive.Value)
                   && (log.process_name != "ThreadReply")
                select new
                {
                    log.Id,
                    log.ContactId,
                    log.ClientId,
                    log.DataFileId,
                    log.Subject,
                    log.Body,
                    log.SentAt,
                    log.IsSuccess,
                    log.ErrorMessage,
                    log.ToEmail,
                    log.process_name,
                    log.CampaignId,

                    Name = contact.full_name,
                    FirstName = contact.first_name,
                    LastName = contact.last_name,
                    Email = contact.email,
                    address = contact.country_or_address,
                    Website = contact.website,
                    Company = contact.company_name,
                    JobTitle = contact.job_title,
                    LinkedIn = contact.linkedin_url
                }
            );

            if (!string.IsNullOrWhiteSpace(search))
            {
                var q = search.Trim().ToLower();
                logsQuery = logsQuery.Where(log =>
                    (log.Name != null && log.Name.ToLower().Contains(q)) ||
                    (log.ToEmail != null && log.ToEmail.ToLower().Contains(q)) ||
                    (log.Company != null && log.Company.ToLower().Contains(q)) ||
                    (log.JobTitle != null && log.JobTitle.ToLower().Contains(q)) ||
                    (log.Subject != null && log.Subject.ToLower().Contains(q)) ||
                    (log.process_name != null && log.process_name.ToLower().Contains(q)) ||
                    (log.address != null && log.address.ToLower().Contains(q))
                );
            }

            logsQuery = logsQuery.OrderByDescending(log => log.SentAt);

            if (pageNumber.HasValue)
            {
                var safePage = Math.Max(1, pageNumber.Value);
                var safePageSize = Math.Clamp(pageSize, 1, 100);
                var totalCount = await logsQuery.CountAsync();
                var successCount = await logsQuery.CountAsync(log => log.IsSuccess);
                var data = await logsQuery
                    .Skip((safePage - 1) * safePageSize)
                    .Take(safePageSize)
                    .ToListAsync();

                return Ok(new
                {
                    data,
                    totalCount,
                    pageNumber = safePage,
                    pageSize = safePageSize,
                    totalPages = (int)Math.Ceiling(totalCount / (double)safePageSize),
                    successCount,
                    failedCount = totalCount - successCount
                });
            }

            var logs = await logsQuery.ToListAsync();

            return Ok(logs);
        }

        [HttpGet("campaign-email-counts")]
        public async Task<IActionResult> GetCampaignEmailCounts([FromQuery] int clientId,[FromQuery] DateTime? startDate = null,[FromQuery] DateTime? endDate = null,[FromQuery] int? outboxId = null)
        {
            var endDateInclusive = endDate?.Date.AddDays(1).AddTicks(-1);

            var counts = await _context.EmailLogs
                .Where(log => log.ClientId == clientId
                    && log.CampaignId.HasValue
                    && (!outboxId.HasValue || log.outboxid == outboxId.Value)
                    && (!startDate.HasValue || log.SentAt >= startDate.Value.Date)
                    && (!endDateInclusive.HasValue || log.SentAt <= endDateInclusive.Value))
                .GroupBy(log => log.CampaignId!.Value)
                .Select(group => new
                {
                    campaignId = group.Key,
                    sentCount = group.Count()
                })
                .ToListAsync();

            return Ok(counts);
        }

        [HttpPost("dashboard-card-counts")]
        public async Task<IActionResult> GetDashboardCardCounts([FromBody] DashboardCardCountsRequest request)
        {
            if (request == null || request.ClientId <= 0)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "clientId must be greater than 0."
                });
            }

            var clientId = request.ClientId;
            var campaignId = request.CampaignId;
            var startDate = request.StartDate;
            var endDate = request.EndDate;
            var outboxId = request.OutboxId;
            var excludeBots = request.ExcludeBots;
            var endDateInclusive = endDate?.Date.AddDays(1).AddTicks(-1);

            var emailLogsQuery = _context.EmailLogs
                .AsNoTracking()
                .Where(log => log.ClientId == clientId
                    && (!campaignId.HasValue || log.CampaignId == campaignId.Value)
                    && (!outboxId.HasValue || log.outboxid == outboxId.Value)
                    && (!startDate.HasValue || log.SentAt >= startDate.Value.Date)
                    && (!endDateInclusive.HasValue || log.SentAt <= endDateInclusive.Value)
                    && (log.process_name != "ThreadReply"));

            var sentCount = await emailLogsQuery.CountAsync(log => log.IsSuccess);
            var errorCount = await emailLogsQuery.CountAsync(log => !log.IsSuccess);
            var bounceback = await emailLogsQuery.CountAsync(log => log.IsBounced);

            var autoReplies = await _context.EmailReplies
                .AsNoTracking()
                .CountAsync(reply => reply.ClientId == clientId
                    && reply.IsAutoReply
                    && (!campaignId.HasValue || reply.CampaignId == campaignId.Value)
                    && (!outboxId.HasValue || (reply.TrackingId.HasValue && _context.EmailLogs.Any(log =>
                        log.TrackingId == reply.TrackingId && log.outboxid == outboxId.Value)))
                    && (!startDate.HasValue || reply.Date >= startDate.Value.Date)
                    && (!endDateInclusive.HasValue || reply.Date <= endDateInclusive.Value));

            var trackingQuery = _context.EmailTrackingLogs
                .AsNoTracking()
                .Where(t => t.ClientId == clientId
                    && (!campaignId.HasValue || t.CampaignId == campaignId.Value)
                    && (!outboxId.HasValue || _context.EmailLogs.Any(e => e.TrackingId == t.TrackingId && e.outboxid == outboxId.Value))
                    && (!startDate.HasValue || t.Timestamp >= startDate.Value.Date)
                    && (!endDateInclusive.HasValue || t.Timestamp <= endDateInclusive.Value)
                    && (!excludeBots || !t.IsBot.HasValue || !t.IsBot.Value));

            var trackingData = await trackingQuery
                .Select(t => new
                {
                    t.Email,
                    t.EventType
                })
                .ToListAsync();

            var uniqueOpens = trackingData
                .Where(item => item.EventType == "Open" && !string.IsNullOrWhiteSpace(item.Email))
                .Select(item => item.Email.Trim().ToLower())
                .Distinct()
                .Count();

            var uniqueClicks = trackingData
                .Where(item => item.EventType == "Click" && !string.IsNullOrWhiteSpace(item.Email))
                .Select(item => item.Email.Trim().ToLower())
                .Distinct()
                .Count();

            var totalClicks = trackingData.Count(item => item.EventType == "Click");

            return Ok(new
            {
                sent = sentCount,
                opens = uniqueOpens,
                clicks = uniqueClicks,
                totalClicks,
                errors = errorCount,
                bounceback,
                autoReplies
            });
        }


        [HttpPost("dashboard-bounceback-details")]
        public async Task<IActionResult> GetDashboardBounceBackDetails([FromBody] DashboardBounceBackDetailsRequest request)
        {
            if (request == null || request.ClientId <= 0)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "clientId must be greater than 0."
                });
            }

            var clientId = request.ClientId;
            var campaignId = request.CampaignId;
            var startDate = request.StartDate;
            var endDate = request.EndDate;
            var outboxId = request.OutboxId;
            var endDateInclusive = endDate?.Date.AddDays(1).AddTicks(-1);
            var safePage = Math.Max(1, request.PageNumber);
            var safePageSize = Math.Clamp(request.PageSize, 1, 100);

            var bounceQuery =
                from log in _context.EmailLogs.AsNoTracking()
                join contact in _context.contacts.AsNoTracking()
                    on log.ContactId equals contact.id into contactGroup
                from contact in contactGroup.DefaultIfEmpty()
                let bounce = _context.EmailBounces.AsNoTracking()
                    .Where(b => b.ClientId == log.ClientId &&
                        ((b.EmailLogId.HasValue && b.EmailLogId.Value == log.Id) ||
                         (log.TrackingId.HasValue && b.TrackingId == log.TrackingId)))
                    .OrderByDescending(b => b.BounceDate)
                    .FirstOrDefault()
                where log.ClientId == clientId
                   && log.IsBounced
                   && (!campaignId.HasValue || log.CampaignId == campaignId.Value)
                   && (!outboxId.HasValue || log.outboxid == outboxId.Value)
                   && (!startDate.HasValue || log.SentAt >= startDate.Value.Date)
                   && (!endDateInclusive.HasValue || log.SentAt <= endDateInclusive.Value)
                   && (log.process_name != "ThreadReply")
                select new
                {
                    log.Id,
                    log.ContactId,
                    log.ClientId,
                    log.DataFileId,
                    log.CampaignId,
                    log.Subject,
                    log.SentAt,
                    log.ToEmail,
                    log.SenderEmailId,
                    log.Provider,
                    log.process_name,
                    log.IsSuccess,
                    log.IsBounced,
                    log.ErrorMessage,
                    BounceReason = log.BounceReason ?? (bounce != null ? bounce.Reason ?? bounce.DiagnosticCode : null),
                    BounceDate = log.BounceDate ?? (bounce != null ? (DateTime?)bounce.BounceDate : null),
                    BounceType = bounce != null ? bounce.BounceType : null,
                    StatusCode = bounce != null ? bounce.StatusCode : null,
                    DiagnosticCode = bounce != null ? bounce.DiagnosticCode : null,
                    RemoteServer = bounce != null ? bounce.RemoteServer : null,
                    Name = contact.full_name,
                    FirstName = contact.first_name,
                    LastName = contact.last_name,
                    Email = contact.email,
                    address = contact.country_or_address,
                    Website = contact.website,
                    Company = contact.company_name,
                    JobTitle = contact.job_title,
                    LinkedIn = contact.linkedin_url
                };

            if (!string.IsNullOrWhiteSpace(request.Search))
            {
                var q = request.Search.Trim().ToLower();
                bounceQuery = bounceQuery.Where(log =>
                    (log.Name != null && log.Name.ToLower().Contains(q)) ||
                    (log.ToEmail != null && log.ToEmail.ToLower().Contains(q)) ||
                    (log.Company != null && log.Company.ToLower().Contains(q)) ||
                    (log.JobTitle != null && log.JobTitle.ToLower().Contains(q)) ||
                    (log.Subject != null && log.Subject.ToLower().Contains(q)) ||
                    (log.SenderEmailId != null && log.SenderEmailId.ToLower().Contains(q)) ||
                    (log.BounceReason != null && log.BounceReason.ToLower().Contains(q)) ||
                    (log.BounceType != null && log.BounceType.ToLower().Contains(q)) ||
                    (log.StatusCode != null && log.StatusCode.ToLower().Contains(q))
                );
            }

            var totalCount = await bounceQuery.CountAsync();
            var data = await bounceQuery
                .OrderByDescending(log => log.BounceDate ?? log.SentAt)
                .Skip((safePage - 1) * safePageSize)
                .Take(safePageSize)
                .ToListAsync();

            return Ok(new
            {
                data,
                totalCount,
                pageNumber = safePage,
                pageSize = safePageSize,
                totalPages = (int)Math.Ceiling(totalCount / (double)safePageSize),
                bounceBackCount = totalCount
            });
        }

        [HttpGet("dashboard-summary")]
        public async Task<IActionResult> GetDashboardSummary(
            [FromQuery] int clientId,
            [FromQuery] string dateRange = "1d"
        )
        {
            if (clientId <= 0)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "clientId must be greater than 0."
                });
            }

            var dataFileIds = await _context.data_files
                .AsNoTracking()
                .Where(df => df.client_id == clientId)
                .Select(df => df.id)
                .ToListAsync();

            if (!dataFileIds.Any())
            {
                return Ok(new
                {
                    success = true,
                    totalContacts = 0,
                    emailsGenerated = 0,
                    emailsSent = 0,
                    sendRate = 0,
                    kraftRate = 0,
                    chartData = Array.Empty<object>()
                });
            }

            var contacts = await _context.contacts
                .AsNoTracking()
                .Where(c => c.DataFileId.HasValue && dataFileIds.Contains(c.DataFileId.Value))
                .Select(c => new
                {
                    c.updated_at,
                    c.email_sent_at
                })
                .ToListAsync();

            var totalContacts = contacts.Count;
            var now = DateTime.Now;

            (DateTime? from, DateTime? to) GetWindow(string range)
            {
                var key = (range ?? "1d").Trim().ToLowerInvariant();
                if (key == "all") return (null, null);
                if (key == "1d")
                {
                    return (now.Date, null);
                }
                if (key == "24h")
                {
                    return (now.AddHours(-24), null);
                }
                if (key == "yesterday")
                {
                    var start = now.Date.AddDays(-1);
                    return (start, start.Date.AddDays(1).AddTicks(-1));
                }
                if (key == "7d")
                {
                    return (now.AddDays(-7), null);
                }
                if (key == "30d")
                {
                    return (now.AddDays(-30), null);
                }
                return (now.Date, null);
            }

            bool InWindow(DateTime? value, DateTime? from, DateTime? to)
            {
                return value.HasValue
                    && (!from.HasValue || value.Value >= from.Value)
                    && (!to.HasValue || value.Value <= to.Value);
            }

            var (windowFrom, windowTo) = GetWindow(dateRange);
            var rangeKey = (dateRange ?? "1d").Trim().ToLowerInvariant();
            var hourly = rangeKey is "1d" or "yesterday" or "24h";
            var today = now.Date;
            var firstBucket = rangeKey switch
            {
                "yesterday" => today.AddDays(-1),
                "24h" => today.AddHours(now.Hour - 23),
                "7d" => today.AddDays(-6),
                "30d" => today.AddDays(-29),
                _ => today
            };
            var bucketCount = hourly ? 24 : rangeKey == "7d" ? 7 : 30;
            DateTime? chartFrom = rangeKey == "all" ? null : firstBucket;
            DateTime? chartTo = rangeKey == "all" ? null
                : hourly ? firstBucket.AddHours(bucketCount) : firstBucket.AddDays(bucketCount);

            async Task<List<DateTime>> ReadDatesAsync(IQueryable<DateTime?> query, bool utc = false)
            {
                var from = utc ? chartFrom?.ToUniversalTime() : chartFrom;
                var to = utc ? chartTo?.ToUniversalTime() : chartTo;
                var dates = await query
                    .Where(date => date.HasValue && (!from.HasValue || date >= from) && (!to.HasValue || date < to))
                    .Select(date => date!.Value)
                    .ToListAsync();
                return utc ? dates.Select(date => DateTime.SpecifyKind(date, DateTimeKind.Utc).ToLocalTime()).ToList() : dates;
            }

            var bounceDates = await ReadDatesAsync(_context.EmailLogs.AsNoTracking()
                .Where(log => log.ClientId == clientId && log.IsBounced && log.process_name != "ThreadReply")
                .Select(log => log.BounceDate ?? log.SentAt));
            var replyDates = await ReadDatesAsync(_context.EmailReplies.AsNoTracking()
                .Where(reply => reply.ClientId == clientId && reply.IsAutoReply)
                .Select(reply => reply.Date));
            var unsubscribeDates = await ReadDatesAsync(_context.UnsubscribedContacts.AsNoTracking()
                .Where(item => item.ClientId == clientId)
                .Select(item => (DateTime?)item.CreatedAt));
            var enquiryDates = await ReadDatesAsync(_context.Notifications.AsNoTracking()
                .Where(item => item.ClientId == clientId &&
                    (item.Source == "WebsiteContact" || item.Source == "WebsiteContactRepeat"))
                .Select(item => (DateTime?)item.CreatedAt), utc: true);

            DateTime Bucket(DateTime date) => rangeKey == "all"
                ? new DateTime(date.Year, date.Month, 1)
                : hourly ? date.Date.AddHours(date.Hour) : date.Date;

            Dictionary<DateTime, int> CountByBucket(IEnumerable<DateTime> dates) =>
                dates.GroupBy(Bucket).ToDictionary(group => group.Key, group => group.Count());

            var generated = CountByBucket(contacts.Where(c => c.updated_at.HasValue).Select(c => c.updated_at!.Value));
            var sent = CountByBucket(contacts.Where(c => c.email_sent_at.HasValue).Select(c => c.email_sent_at!.Value));
            var autoReplies = CountByBucket(replyDates);
            var unsubscribes = CountByBucket(unsubscribeDates);
            var bounceBacks = CountByBucket(bounceDates);
            var websiteEnquiries = CountByBucket(enquiryDates);
            var buckets = rangeKey == "all"
                ? new[] { generated, sent, autoReplies, unsubscribes, bounceBacks, websiteEnquiries }
                    .SelectMany(series => series.Keys).Distinct().OrderBy(date => date)
                : Enumerable.Range(0, bucketCount)
                    .Select(index => hourly ? firstBucket.AddHours(index) : firstBucket.AddDays(index));

            var labelFormat = rangeKey switch
            {
                "all" => "MMM yy",
                "24h" => "d MMM HH:mm",
                "1d" or "yesterday" => "HH:mm",
                _ => "MMM d"
            };
            var chartData = buckets.Select(date => new
            {
                label = date.ToString(labelFormat),
                gen = generated.GetValueOrDefault(date),
                sent = sent.GetValueOrDefault(date),
                autoReplies = autoReplies.GetValueOrDefault(date),
                unsubscribes = unsubscribes.GetValueOrDefault(date),
                bounceBacks = bounceBacks.GetValueOrDefault(date),
                websiteEnquiries = websiteEnquiries.GetValueOrDefault(date)
            }).ToList();

            var emailsGenerated = contacts.Count(c => InWindow(c.updated_at, windowFrom, windowTo));
            var emailsSent = contacts.Count(c => InWindow(c.email_sent_at, windowFrom, windowTo));
            var sendRate = emailsGenerated > 0 ? (int)Math.Round((emailsSent / (double)emailsGenerated) * 100) : 0;
            var kraftRate = totalContacts > 0 ? (int)Math.Round((emailsGenerated / (double)totalContacts) * 100) : 0;

            return Ok(new
            {
                success = true,
                totalContacts,
                emailsGenerated,
                emailsSent,
                sendRate,
                kraftRate,
                chartData
            });
        }
        [HttpGet("favorite-contacts")]
        public async Task<IActionResult> GetFavoriteContacts([FromQuery] int clientId)
        {
            if (clientId <= 0) return BadRequest(new { message = "Valid clientId is required." });

            var contactIds = await _context.favorite_contacts.AsNoTracking()
                .Where(favorite => favorite.client_id == clientId)
                .Select(favorite => favorite.contact_id)
                .ToListAsync();

            return Ok(new { contactIds });
        }

        public sealed class FavoriteContactRequest
        {
            public int ClientId { get; set; }
            public int ContactId { get; set; }
            public bool IsFavorite { get; set; }
        }

        [HttpPost("favorite-contacts")]
        public async Task<IActionResult> SetFavoriteContact([FromBody] FavoriteContactRequest request)
        {
            if (request.ClientId <= 0 || request.ContactId <= 0)
                return BadRequest(new { message = "Valid clientId and contactId are required." });

            var belongsToClient = await _context.contacts.AsNoTracking()
                .AnyAsync(contact => contact.id == request.ContactId &&
                    contact.DataFileId.HasValue && _context.data_files.Any(file =>
                        file.id == contact.DataFileId.Value && file.client_id == request.ClientId));
            if (!belongsToClient) return NotFound(new { message = "Contact not found for this client." });

            var favorite = await _context.favorite_contacts.FindAsync(request.ClientId, request.ContactId);
            if (request.IsFavorite && favorite == null)
                _context.favorite_contacts.Add(new FavoriteContact
                {
                    client_id = request.ClientId,
                    contact_id = request.ContactId
                });
            else if (!request.IsFavorite && favorite != null)
                _context.favorite_contacts.Remove(favorite);

            await _context.SaveChangesAsync();
            return Ok(new { request.ContactId, request.IsFavorite });
        }

        [HttpGet("favorite-collections")]
        public async Task<IActionResult> GetFavoriteCollections([FromQuery] int clientId)
        {
            if (clientId <= 0) return BadRequest(new { message = "Valid clientId is required." });

            var favorites = await _context.favorite_collections.AsNoTracking()
                .Where(item => item.client_id == clientId)
                .Select(item => new { item.item_type, item.item_id })
                .ToListAsync();

            return Ok(new
            {
                listIds = favorites.Where(item => item.item_type == "list").Select(item => item.item_id),
                viewIds = favorites.Where(item => item.item_type == "view").Select(item => item.item_id)
            });
        }

        public sealed class FavoriteCollectionRequest
        {
            public int ClientId { get; set; }
            public string ItemType { get; set; } = "";
            public int ItemId { get; set; }
            public bool IsFavorite { get; set; }
        }

        [HttpPost("favorite-collections")]
        public async Task<IActionResult> SetFavoriteCollection([FromBody] FavoriteCollectionRequest request)
        {
            if (request.ClientId <= 0 || (request.ItemType != "list" && request.ItemType != "view"))
                return BadRequest(new { message = "Valid clientId and itemType are required." });

            var belongsToClient = request.ItemType == "list"
                ? request.ItemId > 0 && await _context.data_files.AnyAsync(item =>
                    item.id == request.ItemId && item.client_id == request.ClientId)
                : request.ItemId == UnsubscribeSystemViewId || await _context.crm_views.AnyAsync(item =>
                    item.id == request.ItemId && item.client_id == request.ClientId);
            if (!belongsToClient) return NotFound(new { message = "List or view not found for this client." });

            var favorite = await _context.favorite_collections.FindAsync(
                request.ClientId, request.ItemType, request.ItemId);
            if (request.IsFavorite && favorite == null)
                _context.favorite_collections.Add(new FavoriteCollection
                {
                    client_id = request.ClientId,
                    item_type = request.ItemType,
                    item_id = request.ItemId
                });
            else if (!request.IsFavorite && favorite != null)
                _context.favorite_collections.Remove(favorite);

            await _context.SaveChangesAsync();
            return Ok(new { request.ItemType, request.ItemId, request.IsFavorite });
        }

        private static (DateTime? from, DateTime? to) DashboardActivityWindow(string dateRange)
        {
            var now = DateTime.Now;
            return (dateRange ?? "1d").ToLowerInvariant() switch
            {
                "all" => (null, null),
                "24h" => (now.AddHours(-24), null),
                "yesterday" => (now.Date.AddDays(-1), now.Date),
                "7d" => (now.AddDays(-7), null),
                "30d" => (now.AddDays(-30), null),
                _ => (now.Date, null)
            };
        }

        [HttpGet("dashboard-website-enquiries")]
        public async Task<IActionResult> GetDashboardWebsiteEnquiries(
            [FromQuery] int clientId, [FromQuery] string dateRange = "1d")
        {
            if (clientId <= 0) return BadRequest(new { message = "Valid clientId is required." });
            var (from, to) = DashboardActivityWindow(dateRange);
            var websiteListIds = _context.website_api_keys.AsNoTracking()
                .Where(item => item.client_id == clientId)
                .Select(item => item.data_file_id);

            var counts = await _context.contacts.AsNoTracking()
                .Where(contact => contact.DataFileId.HasValue &&
                    websiteListIds.Contains(contact.DataFileId.Value) &&
                    (!from.HasValue || contact.created_at >= from.Value) &&
                    (!to.HasValue || contact.created_at < to.Value))
                .GroupBy(contact => contact.DataFileId!.Value)
                .Select(group => new { dataFileId = group.Key, filteredCount = group.Count() })
                .ToListAsync();

            return Ok(counts);
        }

        [HttpGet("dashboard-recent-unsubscribed")]
        public async Task<IActionResult> GetDashboardRecentUnsubscribed(
            [FromQuery] int clientId, [FromQuery] string dateRange = "1d")
        {
            if (clientId <= 0) return BadRequest(new { message = "Valid clientId is required." });
            var (from, to) = DashboardActivityWindow(dateRange);

            var query = _context.UnsubscribedContacts.AsNoTracking()
                .Where(item => item.ClientId == clientId &&
                    (!from.HasValue || item.CreatedAt >= from.Value) &&
                    (!to.HasValue || item.CreatedAt < to.Value));

            var totalCount = await query.CountAsync();
            var contacts = await query
                .OrderByDescending(item => item.CreatedAt)
                .Take(3)
                .Select(item => new
                {
                    item.Email,
                    item.CreatedAt,
                    name = _context.contacts.Where(contact => contact.id == item.ContactId)
                        .Select(contact => contact.full_name).FirstOrDefault(),
                    company = _context.contacts.Where(contact => contact.id == item.ContactId)
                        .Select(contact => contact.company_name).FirstOrDefault()
                })
                .ToListAsync();

            return Ok(new { totalCount, contacts });
        }

        [HttpGet("dashboard-recent-mail-events")]
        public async Task<IActionResult> GetDashboardRecentMailEvents(
            [FromQuery] int clientId, [FromQuery] string dateRange = "1d")
        {
            if (clientId <= 0) return BadRequest(new { message = "Valid clientId is required." });
            var (from, to) = DashboardActivityWindow(dateRange);

            var bounceQuery = _context.EmailLogs.AsNoTracking()
                .Where(log => log.ClientId == clientId && log.IsBounced && log.process_name != "ThreadReply" &&
                    (!from.HasValue || (log.BounceDate ?? log.SentAt) >= from.Value) &&
                    (!to.HasValue || (log.BounceDate ?? log.SentAt) < to.Value));
            var bounceBackCount = await bounceQuery.CountAsync();
            var bounceBack = await bounceQuery
                .OrderByDescending(log => log.BounceDate ?? log.SentAt)
                .Take(3)
                .Select(log => new
                {
                    email = log.ToEmail,
                    name = log.EmailRecipientName,
                    detail = log.BounceReason,
                    date = log.BounceDate ?? log.SentAt
                })
                .ToListAsync();

            var autoReplyQuery = _context.EmailReplies.AsNoTracking()
                .Where(reply => reply.ClientId == clientId && reply.IsAutoReply &&
                    (!from.HasValue || reply.Date >= from.Value) &&
                    (!to.HasValue || reply.Date < to.Value));
            var autoReplyCount = await autoReplyQuery.CountAsync();
            var autoReplies = await autoReplyQuery
                .OrderByDescending(reply => reply.Date ?? reply.CreatedAt)
                .Take(3)
                .Select(reply => new
                {
                    email = reply.FromEmail,
                    name = reply.FromName,
                    detail = reply.Subject,
                    date = reply.Date ?? reply.CreatedAt ?? DateTime.MinValue
                })
                .ToListAsync();

            return Ok(new { bounceBack, autoReplies, bounceBackCount, autoReplyCount });
        }

        [HttpGet("dashboard-contacts")]
        public async Task<IActionResult> GetDashboardContacts(
            [FromQuery] int clientId,
            [FromQuery] int pageNumber = 1,
            [FromQuery] int pageSize = 8,
            [FromQuery] string? search = null,
            [FromQuery] bool favoritesOnly = false,
            [FromQuery] string? sortBy = null,
            [FromQuery] string? sortDirection = null)
        {
            try
            {
                if (clientId <= 0)
                    return BadRequest(new
                    {
                        success = false,
                        message = "clientId must be greater than 0."
                    });

                pageNumber = Math.Max(1, pageNumber);
                pageSize = Math.Clamp(pageSize, 1, 50);

                var dataFileIds = _context.data_files
                    .AsNoTracking()
                    .Where(df => df.client_id == clientId)
                    .Select(df => df.id);

                var contactsQuery = _context.contacts
                    .AsNoTracking()
                    .Where(c => c.DataFileId.HasValue && dataFileIds.Contains(c.DataFileId.Value));

                if (favoritesOnly)
                    contactsQuery = contactsQuery.Where(contact => _context.favorite_contacts.Any(favorite =>
                        favorite.client_id == clientId && favorite.contact_id == contact.id));

                if (!string.IsNullOrWhiteSpace(search))
                {
                    var searchTerm = search.Trim();
                    var searchPattern = $"%{searchTerm}%";
                    contactsQuery = contactsQuery.Where(c =>
                        (c.full_name != null && EF.Functions.Like(c.full_name, searchPattern)) ||
                        (c.email != null && EF.Functions.Like(c.email, searchPattern)) ||
                        (c.company_name != null && EF.Functions.Like(c.company_name, searchPattern)) ||
                        (c.job_title != null && EF.Functions.Like(c.job_title, searchPattern)) ||
                        (c.country_or_address != null && EF.Functions.Like(c.country_or_address, searchPattern)));
                }

                var descending = string.Equals(sortDirection, "desc", StringComparison.OrdinalIgnoreCase);
                var orderedContacts = (sortBy?.ToLowerInvariant()) switch
                {
                    "email" => OrderContactText(contactsQuery, c => c.email, descending),
                    "company_name" => OrderContactText(contactsQuery, c => c.company_name, descending),
                    "job_title" => OrderContactText(contactsQuery, c => c.job_title, descending),
                    "country_or_address" => OrderContactText(contactsQuery, c => c.country_or_address, descending),
                    "status" => OrderContacts(contactsQuery, c => c.email_sent_at != null ? 2 : c.updated_at != null ? 1 : 0, descending),
                    "favorite" => OrderContacts(contactsQuery, c => _context.favorite_contacts.Any(f => f.client_id == clientId && f.contact_id == c.id), descending),
                    "full_name" when descending => OrderContactText(contactsQuery, c => c.full_name, true),
                    _ => contactsQuery
                        .OrderBy(c => c.full_name != null && EF.Functions.Like(c.full_name.Trim(), "[A-Za-z]%") ? 0 : 1)
                        .ThenBy(c => c.full_name != null ? c.full_name.Trim() : "")
                        .ThenBy(c => c.id)
                };

                var rows = await orderedContacts
                    .Skip((pageNumber - 1) * pageSize)
                    .Take(pageSize + 1)
                    .Select(c => new
                    {
                        c.id,
                        DataFileId = c.DataFileId ?? 0,
                        c.full_name,
                        c.email,
                        c.company_name,
                        c.job_title,
                        c.country_or_address,
                        c.updated_at,
                        c.email_sent_at
                    })
                    .ToListAsync();

                var hasNextPage = rows.Count > pageSize;
                var contacts = rows.Take(pageSize).ToList();

                return Ok(new
                {
                    success = true,
                    pageNumber,
                    pageSize,
                    hasNextPage,
                    contacts
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An unexpected server error occurred.",
                    error = ex.Message
                });
            }
        }
        [HttpGet("gettrackinglogs")]
        public async Task<IActionResult> GettrackingLogs(
            [FromQuery] int clientId,
            [FromQuery] int? campaignId = null,
            [FromQuery] DateTime? startDate = null,
            [FromQuery] DateTime? endDate = null,
            [FromQuery] int? pageNumber = null,
            [FromQuery] int pageSize = 10,
            [FromQuery] string? detailFilter = null,
            [FromQuery] bool excludeBots = false,
            [FromQuery] string? search = null,
            [FromQuery] int? outboxId = null
        )
        {
            var endDateInclusive = endDate?.Date.AddDays(1).AddTicks(-1);

            var trackingBase = _context.EmailTrackingLogs
                 .Where(t => t.ClientId == clientId
                     && (!campaignId.HasValue || t.CampaignId == campaignId.Value)
                     && (!outboxId.HasValue || _context.EmailLogs.Any(e =>
                         e.TrackingId == t.TrackingId &&
                         e.outboxid == outboxId.Value))

                     // bounced emails exclude by EmailBounces table
                     && !_context.EmailBounces.Any(b =>
                         b.ClientId == t.ClientId &&
                         b.TrackingId == t.TrackingId)

                    // bounced emails exclude by EmailLogs flag
                     && !_context.EmailLogs.Any(e =>
                         e.ClientId == t.ClientId &&
                         e.TrackingId == t.TrackingId &&
                         e.IsBounced == true)

         && (!startDate.HasValue || t.Timestamp >= startDate.Value.Date)
         && (!endDateInclusive.HasValue || t.Timestamp <= endDateInclusive.Value)
         && (!excludeBots || !t.IsBot.HasValue || !t.IsBot.Value));

            switch (detailFilter)
            {
                case "opens":
                    trackingBase = trackingBase.Where(t => t.EventType == "Open");
                    break;
                case "clicks":
                    trackingBase = trackingBase.Where(t => t.EventType == "Click");
                    break;
                case "opens-no-clicks":
                    trackingBase = trackingBase.Where(t =>
                        t.EventType == "Open" &&
                        !_context.EmailTrackingLogs.Any(c =>
                            c.ClientId == t.ClientId &&
                            c.Email == t.Email &&
                            c.EventType == "Click" &&
                            (!campaignId.HasValue || c.CampaignId == campaignId.Value) &&
                            (!outboxId.HasValue || _context.EmailLogs.Any(e => e.TrackingId == c.TrackingId && e.outboxid == outboxId.Value)) &&
                            (!startDate.HasValue || c.Timestamp >= startDate.Value.Date) &&
                            (!endDateInclusive.HasValue || c.Timestamp <= endDateInclusive.Value) &&
                            (!excludeBots || !c.IsBot.HasValue || !c.IsBot.Value)));
                    break;
                case "opens-and-clicks":
                    trackingBase = trackingBase.Where(t =>
                        _context.EmailTrackingLogs.Any(o =>
                            o.ClientId == t.ClientId &&
                            o.Email == t.Email &&
                            o.EventType == "Open" &&
                            (!campaignId.HasValue || o.CampaignId == campaignId.Value) &&
                            (!outboxId.HasValue || _context.EmailLogs.Any(e => e.TrackingId == o.TrackingId && e.outboxid == outboxId.Value)) &&
                            (!startDate.HasValue || o.Timestamp >= startDate.Value.Date) &&
                            (!endDateInclusive.HasValue || o.Timestamp <= endDateInclusive.Value) &&
                            (!excludeBots || !o.IsBot.HasValue || !o.IsBot.Value)) &&
                        _context.EmailTrackingLogs.Any(c =>
                            c.ClientId == t.ClientId &&
                            c.Email == t.Email &&
                            c.EventType == "Click" &&
                            (!campaignId.HasValue || c.CampaignId == campaignId.Value) &&
                            (!outboxId.HasValue || _context.EmailLogs.Any(e => e.TrackingId == c.TrackingId && e.outboxid == outboxId.Value)) &&
                            (!startDate.HasValue || c.Timestamp >= startDate.Value.Date) &&
                            (!endDateInclusive.HasValue || c.Timestamp <= endDateInclusive.Value) &&
                            (!excludeBots || !c.IsBot.HasValue || !c.IsBot.Value)));
                    break;
            }

            var logsQuery = (
                from t in _context.EmailTrackingLogs
                join e in _context.EmailLogs
                    on t.TrackingId equals e.TrackingId into emailGroup
                from e in emailGroup.DefaultIfEmpty()
                where trackingBase.Select(x => x.Id).Contains(t.Id)
                select new
                {
                    t.Id,
                    t.Email,
                    t.EventType,
                    t.Timestamp,
                    t.ClientId,
                    t.TargetUrl,
                    t.Full_Name,
                    t.Location,
                    t.Company,
                    t.JobTitle,
                    t.linkedin_URL,
                    t.website,
                    t.TrackingId,
                    t.IPAddress,
                    t.IsBot,
                    t.DataFileId,
                    t.ContactId,
                    t.SegmentId,
                    t.CampaignId,
                    SentAt = e != null ? e.SentAt : null,
                    IsAutoReply = _context.EmailReplies.Any(r =>
                        r.ClientId == t.ClientId &&
                        r.TrackingId == t.TrackingId &&
                        r.IsAutoReply)
                }
            );

            if (!string.IsNullOrWhiteSpace(search))
            {
                var q = search.Trim().ToLower();
                logsQuery = logsQuery.Where(log =>
                    (log.Full_Name != null && log.Full_Name.ToLower().Contains(q)) ||
                    (log.Email != null && log.Email.ToLower().Contains(q)) ||
                    (log.Company != null && log.Company.ToLower().Contains(q)) ||
                    (log.JobTitle != null && log.JobTitle.ToLower().Contains(q)) ||
                    (log.Location != null && log.Location.ToLower().Contains(q)) ||
                    (log.IPAddress != null && log.IPAddress.ToLower().Contains(q))
                );
            }

            logsQuery = logsQuery.OrderByDescending(log => log.Timestamp);

            if (pageNumber.HasValue)
            {
                var safePage = Math.Max(1, pageNumber.Value);
                var safePageSize = Math.Clamp(pageSize, 1, 100);
                var totalCount = await logsQuery.CountAsync();
                var data = await logsQuery
                    .Skip((safePage - 1) * safePageSize)
                    .Take(safePageSize)
                    .ToListAsync();

                return Ok(new
                {
                    data,
                    totalCount,
                    pageNumber = safePage,
                    pageSize = safePageSize,
                    totalPages = (int)Math.Ceiling(totalCount / (double)safePageSize)
                });
            }

            var logs = await logsQuery.ToListAsync();

            return Ok(logs);
        }
        //[HttpGet("getlogs-by-segment")]
        //public async Task<IActionResult> GetLogsBySegment([FromQuery] int clientId, [FromQuery] int? segmentId= null, [FromQuery] int? campaignId = null)
        //{
        //    bool isValid = await _context.segments
        //        .AnyAsync(s => s.Id == segmentId && s.ClientId == clientId);

        //    if (!isValid)
        //        return BadRequest("Invalid clientId or segmentId.");

        //    var logs = await (
        //        from log in _context.EmailLogs
        //        join contact in _context.contacts
        //            on log.ContactId equals contact.id into contactGroup
        //        from contact in contactGroup.DefaultIfEmpty()
        //        where log.ClientId == clientId
        //              && log.SegmentId == segmentId   // 👈 Direct filter
        //              && (!campaignId.HasValue || log.CampaignId == campaignId.Value)
        //        orderby log.SentAt descending
        //        select new
        //        {
        //            log.Id,
        //            log.ContactId,
        //            log.ClientId,
        //            log.DataFileId,
        //            log.TrackingId,
        //            log.SegmentId,
        //            log.Subject,
        //            log.Body,
        //            log.SentAt,
        //            log.IsSuccess,
        //            log.ErrorMessage,
        //            log.ToEmail,
        //            log.process_name,
        //            log.CampaignId,

        //            Name = contact.full_name,
        //            Email = contact.email,
        //            Address = contact.country_or_address,
        //            Website = contact.website,
        //            Company = contact.company_name,
        //            JobTitle = contact.job_title,
        //            LinkedIn = contact.linkedin_url
        //        }
        //    )
        //    .Take(1000)
        //    .ToListAsync();

        //    return Ok(logs);
        //}

        //[HttpGet("gettrackinglogs-by-segment")]
        //public async Task<IActionResult> GetTrackingLogsBySegment([FromQuery] int clientId, [FromQuery] int? segmentId= null, [FromQuery] int? campaignId = null)
        //{
        //    // Step 1: Validate segmentId belongs to clientId
        //    bool isValid = await _context.segments
        //        .AnyAsync(s => s.Id == segmentId && s.ClientId == clientId);

        //    if (!isValid)
        //        return BadRequest("Invalid clientId or segmentId.");

        //    // Step 2: Use a join approach
        //    var logs = await (
        //        from t in _context.EmailTrackingLogs
        //        join e in _context.EmailLogs
        //            on new { t.TrackingId, t.ClientId, t.SegmentId }
        //            equals new { e.TrackingId, e.ClientId, e.SegmentId }
        //            into emailGroup
        //        from e in emailGroup.DefaultIfEmpty()   // 👈 left join
        //        where t.ClientId == clientId && t.SegmentId == segmentId && (!campaignId.HasValue || t.CampaignId == campaignId.Value)
        //        orderby t.Timestamp descending
        //        select new
        //        {
        //            t.Id,
        //            t.Email,
        //            t.EventType,
        //            t.Timestamp,
        //            t.ClientId,
        //            t.TargetUrl,
        //            t.ZohoViewName,
        //            t.Full_Name,
        //            t.Location,
        //            t.Company,
        //            t.JobTitle,
        //            t.linkedin_URL,
        //            t.website,
        //            t.TrackingId,
        //            t.UserAgent,
        //            t.IPAddress,
        //            t.IsBot,
        //            t.Browser,
        //            t.DataFileId,
        //            t.ContactId,
        //            t.SegmentId,
        //            t.CampaignId,
        //            t.BlueprintId,
        //            SentAt = e != null ? e.SentAt : null   // 👈 Second table se field
        //        }
        //    )
        //    .Take(1000)
        //    .ToListAsync();

        //    return Ok(logs);
        //}

        [HttpPost("Creat-Segments")]
        public async Task<IActionResult> CreateSegment([FromQuery] int ClientId, [FromBody] CreateSegmentDto dto)
        {
            try
            {
                // Validate input
                if (dto.ContactIds == null || !dto.ContactIds.Any())
                {
                    return BadRequest(new { message = "ContactIds cannot be empty" });
                }

                // Validate DataFile exists
                var dataFileExists = await _context.data_files
                    .AnyAsync(df => df.id == dto.DataFileId && df.client_id == ClientId);

                //if (!dataFileExists)
                //{
                //    return BadRequest(new { message = "Invalid ClientId or DataFileId. No matching data file found." });
                //}

                // Create a comma-separated list of contact IDs for SQL query
                var contactIdsList = dto.ContactIds.Distinct().ToList();
                var contactIdsString = string.Join(",", contactIdsList);

                // Use FromSqlRaw to avoid EF Core query translation issues
                var existingContactIds = await _context.contacts
                    .FromSqlRaw($"SELECT * FROM contacts WHERE id IN ({contactIdsString})")
                    .Select(c => c.id)
                    .ToListAsync();

                var invalidContactIds = contactIdsList.Except(existingContactIds).ToList();

                // Check if there are any valid contacts
                if (!existingContactIds.Any())
                {
                    return BadRequest(new
                    {
                        message = "None of the provided contacts exist. Segment not created.",
                        invalidContactCount = invalidContactIds.Count,
                        invalidContactIds = invalidContactIds
                    });
                }

                // Create segment with valid contacts only
                var segment = new Segment
                {
                    Name = dto.Name,
                    ClientId = ClientId,
                    Description = dto.Description,
                    DataFileId = dto.DataFileId,
                    CreatedAt = DateTime.UtcNow
                };

                _context.segments.Add(segment);
                await _context.SaveChangesAsync();

                // Batch insert segment contacts (only valid ones)
                var segmentContacts = existingContactIds.Select(contactId => new SegmentContact
                {
                    SegmentId = segment.Id,
                    ContactId = contactId,
                    AddedAt = DateTime.UtcNow
                }).ToList();

                _context.segmentContacts.AddRange(segmentContacts);
                await _context.SaveChangesAsync();

                // Prepare response message
                var message = invalidContactIds.Any()
                    ? $"Segment created successfully. {invalidContactIds.Count} invalid contact(s) found and skipped. {existingContactIds.Count} contact(s) added successfully."
                    : "Segment created successfully";

                var response = new
                {
                    message = message,
                    segmentId = segment.Id,
                    contactsAdded = existingContactIds.Count,
                    contactsRequested = contactIdsList.Count,
                    validContactCount = existingContactIds.Count,
                    invalidContactCount = invalidContactIds.Count
                };

                // Add invalid contact IDs to response if any exist
                if (invalidContactIds.Any())
                {
                    return Ok(new
                    {
                        response.message,
                        response.segmentId,
                        response.contactsAdded,
                        response.contactsRequested,
                        response.validContactCount,
                        response.invalidContactCount,
                        invalidContactIds = invalidContactIds
                    });
                }

                return Ok(response);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    message = "An error occurred while creating the segment",
                    error = ex.Message,
                    innerError = ex.InnerException?.Message
                });
            }
        }


        [HttpGet("get-segments-by-client")]
        public async Task<IActionResult> GetSegmentsByClientId([FromQuery] int clientId)
        {
            var segments = await _context.segments
                .Where(s => s.ClientId == clientId)
                .Select(s => new
                {
                    s.Id,
                    s.Name,
                    s.Description,
                    s.DataFileId,
                    s.ClientId,
                    s.CreatedAt,
                    s.UpdatedAt,

                    // 👇 Count contacts mapped to this segment
                    contactCount = _context.segmentContacts
                        .Count(c => c.SegmentId == s.Id)
                })
                .ToListAsync();

            if (segments == null || segments.Count == 0)
            {
                return NotFound(new { message = "No segments found for this client." });
            }

            return Ok(segments);
        }

        [HttpGet("get-list-by-client")]
        public async Task<IActionResult> GetListByClientId([FromQuery] int clientId)
        {
            var List = await _context.data_files
                .Where(s => s.client_id == clientId)
                .Select(s => new
                {
                    s.id,
                    s.name,
                    s.description,
                    s.client_id,
                    s.created_at,

                    // 👇 Count contacts mapped to this segment
                    contactCount = _context.contacts
                        .Count(c => c.DataFileId == s.id)
                })
                .ToListAsync();

            if (List == null || List.Count == 0)
            {
                return NotFound(new { message = "No segments found for this client." });
            }

            return Ok(List);
        }

        [HttpPost("delete-Datafile-contact")]
        public async Task<IActionResult> DeleteContact([FromQuery] int contactId)
        {
            try
            {
                var contact = await _context.contacts.FirstOrDefaultAsync(c => c.id == contactId);
                if (contact == null)
                    return NotFound(new { message = "Contact not found." });

                var customValues = await _context.contact_custom_field_values
                    .Where(x => x.contact_id == contactId)
                    .ToListAsync();

                _context.contact_custom_field_values.RemoveRange(customValues);
                _context.contacts.Remove(contact);

                await _context.SaveChangesAsync();
                return Ok(new { message = "Contact deleted successfully." });
            }
            catch (DbUpdateException ex)
            {
                return BadRequest(new { message = ex.InnerException?.Message ?? ex.Message });
            }
        }


        [HttpPost("delete-by-segment")]
        public async Task<IActionResult> DeleteByContactIds([FromQuery] int contactId)
        {
            if (contactId <= 0)
                return BadRequest("contactId is required");

            try
            {
                var contacts = await _context.segmentContacts
                    .Where(c => c.ContactId == contactId)
                    .ToListAsync();

                if (!contacts.Any())
                {
                    return NotFound(new { message = "Contact not found." });
                }

                _context.segmentContacts.RemoveRange(contacts);
                await _context.SaveChangesAsync();

                return Ok(new { message = "Contact deleted successfully.", deletedCount = contacts.Count });
            }
            catch (Exception ex)
            {
                return StatusCode(500, ex.Message);
            }
        }



        [HttpGet("segment/{segmentId}/contacts")]
        public async Task<IActionResult> GetContactsBySegmentId(int segmentId)
        {
            var contacts = await _contactRepository.GetContactBySegment(segmentId);
            return Ok(contacts);
        }

        [HttpGet("contacts/by-client-segment")]
        public async Task<IActionResult> GetContactsBySegmentId(
     [FromQuery] int clientId,
     [FromQuery] int segmentId,
     [FromQuery] bool isFollowUp,
     [FromQuery] bool notKrafted,
     [FromQuery] bool kraftedNotSent)
        {
            if (clientId <= 0 || segmentId <= 0)
                return BadRequest("clientId aur segmentId dono 0 se bade hone chahiye.");

            var segment = await _context.segments
                .FirstOrDefaultAsync(s => s.Id == segmentId && s.ClientId == clientId);

            if (segment == null)
                return NotFound("Is client ke liye segment nahi mila.");

            // ✅ Base Query (JOIN with SegmentContacts)
            var query = _context.contacts
                .Where(c =>
                    _context.segmentContacts
                        .Any(sc => sc.SegmentId == segmentId && sc.ContactId == c.id)
                    &&
                    !_context.UnsubscribedContacts
                        .Any(uc => uc.ClientId == clientId && uc.Email == c.email)
                );

            // ✅ Filter: Not Krafted
            if (notKrafted)
            {
                query = query.Where(c => c.updated_at == null);
            }

            // ✅ Filter: Krafted but Not Sent
            if (kraftedNotSent)
            {
                query = query.Where(c => c.updated_at != null && c.email_sent_at == null);
            }

            var contacts = await query
                .OrderBy(c => c.id)
                .ToListAsync();

            var result = new List<object>();

            foreach (var c in contacts)
            {
                string finalEmailBody = c.email_body;

                if (isFollowUp)
                {
                    if (c.updated_at < c.email_sent_at)
                    {
                        finalEmailBody = "You have not krafted any email after sending the last email. Please kraft to continue.";
                    }

                    string oldThread = await _contactRepository
                        .BuildEmailThreadAsync(clientId, segment.DataFileId, c.id, segmentId);

                    finalEmailBody = $@"{finalEmailBody}

                    {oldThread}";
                }

                result.Add(new
                {
                    c.id,
                    c.full_name,
                    c.first_name,
                    c.last_name,
                    c.email,
                    c.website,
                    c.company_name,
                    c.job_title,
                    c.linkedin_url,
                    c.country_or_address,
                    c.email_subject,
                    email_body = finalEmailBody,
                    c.email_highlights,
                    c.created_at,
                    c.updated_at,
                    c.email_sent_at,
                    c.CompanyTelephone,
                    c.CompanyEmployeeCount,
                    c.CompanyIndustry,
                    c.CompanyLinkedInURL,
                    hasLinkedInInfo = c.linkedIninformation != null && c.linkedIninformation != "",
                    hasWebSearchData = c.web_search_data != null && c.web_search_data != ""
                });
            }

            return Ok(new
            {
                contactCount = result.Count,
                contacts = result
            });
        }

        [HttpGet("segment-contacts")]
        [HttpPost("segment-contacts")]
        public async Task<IActionResult> GetContactsBySegmentId(
            [FromQuery] int clientId,
            [FromQuery] int segmentId,
            [FromQuery] int pageNumber = 1,
            [FromQuery] int pageSize = 0,
            [FromQuery] string? search = null,
            [FromQuery] bool includeEmailContent = false,
            [FromQuery] string? sortBy = null,
            [FromQuery] string? sortDirection = null,
            // The filter panel's conditions, matched over the whole list here
            // rather than over the page the browser is holding.
            [FromQuery] string? filtersJson = null,
            // Sent in the body by the filter panel; see ContactFilterBody.
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ContactFilterBody? filterBody = null)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filtersJson))
                    filtersJson = filterBody?.FiltersJson;

                var totalTimer = System.Diagnostics.Stopwatch.StartNew();
                var queryTimer = System.Diagnostics.Stopwatch.StartNew();

                if (clientId <= 0 || segmentId <= 0)
                    return BadRequest(new { success = false, message = "clientId and segmentId must be greater than 0" });

                pageNumber = Math.Max(1, pageNumber);
                pageSize = Math.Max(0, Math.Min(pageSize, 200));

                var segmentExists = await _context.segments.AsNoTracking()
                    .AnyAsync(x => x.Id == segmentId && x.ClientId == clientId);
                Console.WriteLine($"[Segment Contacts Timing] Segment: {queryTimer.ElapsedMilliseconds} ms");
                queryTimer.Restart();

                if (!segmentExists)
                    return NotFound(new { success = false, message = "Segment not found." });

                var query = _context.contacts.AsNoTracking()
                    .Where(c => _context.segmentContacts.AsNoTracking()
                        .Any(sc => sc.SegmentId == segmentId && sc.ContactId == c.id));

                if (!string.IsNullOrWhiteSpace(search))
                {
                    var pattern = $"%{search.Trim()}%";
                    query = query.Where(c =>
                        EF.Functions.Like(c.full_name ?? "", pattern) ||
                        EF.Functions.Like(c.first_name ?? "", pattern) ||
                        EF.Functions.Like(c.last_name ?? "", pattern) ||
                        EF.Functions.Like(c.email ?? "", pattern) ||
                        EF.Functions.Like(c.company_name ?? "", pattern) ||
                        EF.Functions.Like(c.job_title ?? "", pattern) ||
                        EF.Functions.Like(c.country_or_address ?? "", pattern));
                }

                var (filteredQuery, filterError) = await ApplyContactPanelFiltersAsync(
                    query, filtersJson, clientId);
                if (filterError != null)
                    return BadRequest(new { success = false, message = filterError });
                query = filteredQuery;

                var contactCount = await query.CountAsync();
                Console.WriteLine($"[Segment Contacts Timing] Count ({contactCount}): {queryTimer.ElapsedMilliseconds} ms");
                queryTimer.Restart();

                var pageQuery = (await SortContactsAsync(query, clientId, sortBy, sortDirection)).AsQueryable();
                if (pageSize > 0)
                {
                    pageQuery = pageQuery
                        .Skip((pageNumber - 1) * pageSize)
                        .Take(pageSize);
                }

                var rows = await pageQuery.Select(c => new
                {
                    c.id,
                    c.DataFileId,
                    c.full_name,
                    c.first_name,
                    c.last_name,
                    c.email,
                    c.website,
                    c.company_name,
                    c.job_title,
                    c.linkedin_url,
                    c.country_or_address,
                    email_subject = includeEmailContent ? c.email_subject : null,
                    email_body = includeEmailContent ? c.email_body : null,
                    email_highlights = includeEmailContent ? c.email_highlights : null,
                    c.created_at,
                    c.updated_at,
                    c.email_sent_at,
                    c.CompanyTelephone,
                    c.CompanyEmployeeCount,
                    c.CompanyIndustry,
                    c.CompanyLinkedInURL,
                    hasLinkedInInfo = c.linkedIninformation != null && c.linkedIninformation != "",
                    hasWebSearchData = c.web_search_data != null && c.web_search_data != "",
                    hasNotes = _context.Notes.Any(n => n.ClientId == clientId && n.ContactId == c.id),
                    isUnsubscribed = c.email != null && _context.UnsubscribedContacts.Any(u =>
                        u.ClientId == clientId && u.Email == c.email),
                    validationRow = _context.contact_validations.AsNoTracking()
                        .FirstOrDefault(v => v.ClientId == clientId && v.ContactId == c.id)
                }).ToListAsync();
                Console.WriteLine($"[Segment Contacts Timing] Page ({rows.Count}, email content: {includeEmailContent}): {queryTimer.ElapsedMilliseconds} ms");

                var contacts = rows.Select(c => new
                {
                    c.id,
                    c.DataFileId,
                    c.full_name,
                    c.first_name,
                    c.last_name,
                    c.email,
                    c.website,
                    c.company_name,
                    c.job_title,
                    c.linkedin_url,
                    c.country_or_address,
                    c.email_subject,
                    c.email_body,
                    c.email_highlights,
                    c.created_at,
                    c.updated_at,
                    c.email_sent_at,
                    c.CompanyTelephone,
                    c.CompanyEmployeeCount,
                    c.CompanyIndustry,
                    c.CompanyLinkedInURL,
                    c.hasLinkedInInfo,
                    c.hasWebSearchData,
                    c.hasNotes,
                    unsubscribe = c.isUnsubscribed ? "Yes" : "No",
                    validation = ValidationColumnsFor(c.validationRow)
                }).ToList();

                Console.WriteLine($"[Segment Contacts Timing] TOTAL: {totalTimer.ElapsedMilliseconds} ms");
                return Ok(new
                {
                    success = true,
                    contactCount,
                    pageNumber,
                    pageSize,
                    totalPages = pageSize > 0 ? (int)Math.Ceiling(contactCount / (double)pageSize) : 1,
                    contacts
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Server error.", error = ex.Message });
            }
        }



        [HttpPost("update-segment")]
        public async Task<IActionResult> UpdateSegmentById([FromQuery] int id, [FromQuery] string name, [FromQuery] string? description)
        {
            if (id == 0)
                return BadRequest("Invalid Segment Id");

            var segment = await _context.segments
                .FirstOrDefaultAsync(s => s.Id == id);

            if (segment == null)
                return NotFound("Segment not found");

            segment.Name = name;
            segment.Description = description;
            segment.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            return Ok("Segment updated successfully");
        }

        [HttpPost("delete-segment")]
        public async Task<IActionResult> DeleteSegment([FromQuery] int segmentId)
        {
            try
            {
                var segment = await _context.segments
                    .FirstOrDefaultAsync(s => s.Id == segmentId);

                if (segment == null)
                    return NotFound(new { message = "Segment not found." });

                _context.segmentContacts.RemoveRange(
                    _context.segmentContacts.Where(sc => sc.SegmentId == segmentId));

                _context.segments.Remove(segment);

                await _context.SaveChangesAsync();

                return Ok(new { message = "Segment deleted successfully." });
            }
            catch (Exception ex)
            {
                return StatusCode(500, ex.Message);
            }
        }

        [HttpGet("user_credit")]
        public async Task<IActionResult> GetCredit([FromQuery] int clientId)
        {
            if (clientId <= 0)
            {
                return BadRequest("clientId is required");
            }

            try
            {
                var credit = await _context.FinalUserCredit
                    .FirstOrDefaultAsync(x => x.ClientId == clientId);

                if (credit == null)
                {
                    return Ok(new
                    {
                        total = 0,
                        canGenerate = false,
                        monthlyLimitExceeded = false
                    });
                }

                // 🧩 Calculate total available credit
                var total = (credit.TotalCredit ?? 0) + (credit.CustomLimit ?? 0);

                // 🧠 Logic for "can generate"
                bool canGenerate = true;
                bool monthlyLimitExceeded = false;

                // 📌 Case 1: No credits at all
                if ((credit.TotalCredit ?? 0) == 0 && (credit.CustomLimit ?? 0) == 0)
                {
                    canGenerate = false;
                }

                // 📌 Case 2: Monthly limit reached and no custom credits left
                if ((credit.LimitUsed ?? 0) >= (credit.MonthlyLimit ?? 0) && (credit.CustomLimit ?? 0) == 0)
                {
                    canGenerate = false;
                    monthlyLimitExceeded = true;
                }

                return Ok(new
                {
                    total,
                    canGenerate,
                    monthlyLimitExceeded
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, $"Internal server error: {ex.Message}");
            }
        }

        [HttpGet("Check_credit")]
        public async Task<IActionResult> CheckCredit([FromQuery] int clientId)
        {
            if (clientId <= 0)
            {
                return BadRequest("clientId is required");
            }

            try
            {
                var total = await _context.FinalUserCredit
                  .Where(x => x.ClientId == clientId)
                  .Select(x => new
                  {
                      x.TotalCredit,
                      x.MonthlyLimit,
                      x.LimitUsed,
                      x.CustomCreditUsed,
                      x.CustomLimit
                  })
                  .FirstOrDefaultAsync();


                if (total == null)
                {
                    return NotFound($"No credit found for client with ID {clientId}");
                }

                return Ok(total);
            }
            catch (Exception ex)
            {
                // Log the exception or handle it based on your requirements
                return StatusCode(500, $"Internal server error: {ex.Message}");
            }
        }



        [HttpGet("UnsubscribeContacts")]
        public async Task<IActionResult> UnsubscribeContacts([FromQuery] int clientId, [FromQuery] string email)
        {
            var response = await _contactRepository.UnsubscribeAsync(
                clientId: clientId,
                email: email);

            return Ok(new
            {
                success = response,
                message = response
                    ? "Unsubscribed successfully."
                    : "Unable to unsubscribe."
            });
        }



        [HttpGet("email-timeline")]
        public async Task<IActionResult> GetEmailTimelineApi(int contactId)
        {
            var result = await _contactRepository.GetEmailTimeline(contactId);

            if (result == null)
                return NotFound("No email data found");

            return Ok(result);
        }

        [HttpGet("contact-details")]
        public async Task<IActionResult> GetContactDetails([FromQuery] int contactId)
        {
            if (contactId <= 0)
                return BadRequest("Invalid contactId");

            try
            {
                var contact = await _context.contacts
                    .Where(c => c.id == contactId)
                    .Select(c => new
                    {
                        // 🔹 Contact Info
                        ContactId = c.id,
                        FullName = c.full_name,
                        FirstName = c.first_name,
                        LastName = c.last_name,
                        Email = c.email,
                        CreatedAt = c.created_at,
                        DataFileId = c.DataFileId,
                        WebSearchData = c.web_search_data,

                        // 🔹 DataFile Info
                        DataFile = _context.data_files
                            .Where(df => df.id == c.DataFileId)
                            .Select(df => new
                            {
                                DataFileId = df.id,
                                DataFileName = df.name,
                                CreatedAt = df.created_at
                            })
                            .FirstOrDefault(),

                        // 🔹 Segments
                        Segments = _context.segmentContacts
                            .Where(sc => sc.ContactId == contactId)
                            .Select(sc => new
                            {
                                SegmentId = sc.SegmentId,
                                SegmentName = sc.Segment.Name,
                                Description = sc.Segment.Description,
                                AddedAt = sc.AddedAt,
                            })
                            .ToList(),

                        // 🔹 Campaigns
                        Campaigns = _context.Campaigns
                            .Where(camp =>
                                camp.ZohoViewId == c.DataFileId.ToString() ||
                                _context.segmentContacts
                                    .Where(sc => sc.ContactId == contactId)
                                    .Select(sc => sc.SegmentId)
                                    .Contains(camp.SegmentId.Value))
                            .Select(camp => new
                            {
                                CampaignId = camp.Id,
                                CampaignName = camp.CampaignName,
                                Description = camp.Description,
                                CreatedAt = camp.CreatedAt,
                                TemplateId = camp.TemplateId,

                                // 🔸 Campaign Source
                                SourceType = camp.ZohoViewId == c.DataFileId.ToString()
                                    ? "DataFile"
                                    : "Segment",

                                SourceId = camp.ZohoViewId == c.DataFileId.ToString()
                                    ? c.DataFileId
                                    : camp.SegmentId,

                                SourceName = camp.ZohoViewId == c.DataFileId.ToString()
                                    ? _context.data_files
                                        .Where(df => df.id == c.DataFileId)
                                        .Select(df => df.name)
                                        .FirstOrDefault()
                                    : _context.segments
                                        .Where(s => s.Id == camp.SegmentId)
                                        .Select(s => s.Name)
                                        .FirstOrDefault(),

                                // 🔸 Template Info
                                Template = camp.TemplateId != null
                                    ? _context.CampaignTemplates
                                        .Where(t => t.Id == camp.TemplateId)
                                        .Select(t => new
                                        {
                                            TemplateId = t.Id,
                                            TemplateName = t.TemplateName,
                                            SelectedModel = t.SelectedModel,
                                            TemplateDefinitionId = t.TemplateDefinitionId,
                                            CreatedAt = t.CreatedAt
                                        })
                                        .FirstOrDefault()
                                    : null
                            })
                            .ToList()
                    })
                    .FirstOrDefaultAsync();

                if (contact == null)
                    return NotFound($"Contact with ID {contactId} not found");

                return Ok(contact);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    message = "Internal server error",
                    error = ex.Message
                });
            }
        }



        [HttpPost("add-contacts-to-existing-segment")]
        public async Task<IActionResult> AddContactsToExistingSegment([FromQuery] int ClientId, [FromQuery] int SegmentId, [FromBody] List<int> ContactIds)
        {
            try
            {
                var result = await _contactRepository.AddContactsToSegmentAsync(ClientId, SegmentId, ContactIds);

                return Ok(result);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    message = ex.Message
                });
            }
        }

        [HttpGet("allcontacts/list-by-clientId")]
        [HttpPost("allcontacts/list-by-clientId")]
        public async Task<IActionResult> GetContactsByClientId(
            [FromQuery] int clientId,
            [FromQuery] int pageNumber = 1,
            [FromQuery] int pageSize = 0,
            [FromQuery] string? search = null,
            [FromQuery] string? sortBy = null,
            [FromQuery] string? sortDirection = null,
            // The filter panel's conditions, matched over the whole list here
            // rather than over the page the browser is holding.
            [FromQuery] string? filtersJson = null,
            // Sent in the body by the filter panel; see ContactFilterBody.
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ContactFilterBody? filterBody = null)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filtersJson))
                    filtersJson = filterBody?.FiltersJson;

                if (clientId <= 0)
                    return BadRequest(new
                    {
                        success = false,
                        message = "clientId must be greater than 0."
                    });

                pageNumber = Math.Max(1, pageNumber);
                pageSize = Math.Max(0, Math.Min(pageSize, 200));

                var contactsQuery =
                    from contact in _context.contacts.AsNoTracking()
                    join dataFile in _context.data_files.AsNoTracking()
                        on contact.DataFileId.Value equals dataFile.id
                    where dataFile.client_id == clientId
                    select contact;

                if (!string.IsNullOrWhiteSpace(search))
                {
                    var searchTerm = search.Trim();
                    var searchPattern = $"%{searchTerm}%";
                    contactsQuery = contactsQuery.Where(c =>
                        (c.full_name != null && EF.Functions.Like(c.full_name, searchPattern)) ||
                        (c.email != null && EF.Functions.Like(c.email, searchPattern)) ||
                        (c.company_name != null && EF.Functions.Like(c.company_name, searchPattern)) ||
                        (c.job_title != null && EF.Functions.Like(c.job_title, searchPattern)) ||
                        (c.country_or_address != null && EF.Functions.Like(c.country_or_address, searchPattern)));
                }

                var (filteredQuery, filterError) = await ApplyContactPanelFiltersAsync(
                    contactsQuery, filtersJson, clientId);
                if (filterError != null)
                    return BadRequest(new { success = false, message = filterError });
                contactsQuery = filteredQuery;

                var contactCount = await contactsQuery.CountAsync();

                var orderedContactsQuery = (await SortContactsAsync(contactsQuery, clientId, sortBy, sortDirection)).AsQueryable();
                if (pageSize > 0)
                {
                    orderedContactsQuery = orderedContactsQuery
                        .Skip((pageNumber - 1) * pageSize)
                        .Take(pageSize);
                }

                var contactsRaw = await orderedContactsQuery
                    .Select(c => new
                    {
                        c.id,
                        DataFileId = c.DataFileId.Value,
                        c.full_name,
                        c.first_name,
                        c.last_name,
                        c.email,
                        c.website,
                        c.company_name,
                        c.job_title,
                        c.linkedin_url,
                        c.country_or_address,
                        c.created_at,
                        c.updated_at,
                        c.email_sent_at,
                        c.CompanyTelephone,
                        c.CompanyEmployeeCount,
                        c.CompanyIndustry,
                        c.CompanyLinkedInURL,
                        hasLinkedInInfo = c.linkedIninformation != null && c.linkedIninformation != "",
                        hasWebSearchData = c.web_search_data != null && c.web_search_data != "",
                        hasNotes = _context.Notes.Any(n =>
                            n.ClientId == clientId && n.ContactId == c.id),
                        isUnsubscribed = c.email != null && _context.UnsubscribedContacts.Any(u =>
                            u.ClientId == clientId && u.Email == c.email),
                        validationRow = _context.contact_validations
                            .AsNoTracking()
                            .FirstOrDefault(v => v.ClientId == clientId && v.ContactId == c.id)
                    })
                    .ToListAsync();

                var pageContactIds = contactsRaw.Select(c => c.id).ToList();

                var customValues = await (
                    from value in _context.contact_custom_field_values.AsNoTracking()
                    join field in _context.crm_custom_fields.AsNoTracking()
                        on value.field_id equals field.id
                    where pageContactIds.Contains(value.contact_id) && field.client_id == clientId
                    select new
                    {
                        value.contact_id,
                        field.field_name,
                        value.value
                    }).ToListAsync();

                var customFieldsByContact = customValues
                    .GroupBy(x => x.contact_id)
                    .ToDictionary(
                        group => group.Key,
                        group => group
                            .Where(x => !string.IsNullOrWhiteSpace(x.field_name))
                            .GroupBy(x => x.field_name.Trim(), StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(
                                field => field.Key,
                                field => field.Last().value,
                                StringComparer.OrdinalIgnoreCase));

                var originalValuesByContact = await LoadOriginalValuesAsync(clientId, pageContactIds);

                var contacts = contactsRaw.Select(c => new
                {
                    c.id,
                    c.DataFileId,
                    c.full_name,
                    c.first_name,
                    c.last_name,
                    c.email,
                    c.website,
                    c.company_name,
                    c.job_title,
                    c.linkedin_url,
                    c.country_or_address,
                    c.created_at,
                    c.updated_at,
                    c.email_sent_at,
                    c.CompanyTelephone,
                    c.CompanyEmployeeCount,
                    c.CompanyIndustry,
                    c.CompanyLinkedInURL,
                    c.hasLinkedInInfo,
                    c.hasWebSearchData,
                    c.hasNotes,
                    unsubscribe = c.isUnsubscribed ? "Yes" : "No",
                    customFields = customFieldsByContact.TryGetValue(c.id, out var fields)
                        ? fields
                        : new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase),
                    originalValues = originalValuesByContact.TryGetValue(c.id, out var originals)
                        ? originals
                        : ContactOriginalValues.Empty(),
                    validation = ValidationColumnsFor(c.validationRow)
                }).ToList();


                return Ok(new
                {
                    success = true,
                    contactCount,
                    pageNumber,
                    pageSize,
                    totalPages = pageSize > 0 ? (int)Math.Ceiling(contactCount / (double)pageSize) : 1,
                    contacts
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An unexpected server error occurred.",
                    error = ex.Message
                });
            }
        }
        [HttpGet("allcontacts/count-by-clientId")]
        public async Task<IActionResult> GetContactCountByClientId([FromQuery] int clientId)
        {
            try
            {
                if (clientId <= 0)
                    return BadRequest(new
                    {
                        success = false,
                        message = "clientId must be greater than 0."
                    });

                // 1️⃣ Get all DataFileIds for this client
                var dataFileIds = await _context.data_files
                    .Where(df => df.client_id == clientId)
                    .Select(df => df.id)
                    .ToListAsync();

                if (!dataFileIds.Any())
                    return Ok(new
                    {
                        success = true,
                        contactCount = 0
                    });

                // 2️⃣ Count contacts directly (NO data loading)
                var contactCount = await _context.contacts
                    .CountAsync(c => c.DataFileId.HasValue &&
                                     dataFileIds.Contains(c.DataFileId.Value));

                return Ok(new
                {
                    success = true,
                    contactCount
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "An unexpected server error occurred.",
                    error = ex.Message
                });
            }
        }
        [HttpPost("clone-contact")]
        public async Task<IActionResult> CloneContact([FromQuery] int contactId)
        {
            if (contactId <= 0)
                return BadRequest(new
                {
                    success = false,
                    message = "Invalid contactId"
                });

            try
            {
                // 1️⃣ Fetch existing contact
                var existingContact = await _context.contacts
                    .FirstOrDefaultAsync(c => c.id == contactId);

                if (existingContact == null)
                    return NotFound(new
                    {
                        success = false,
                        message = "Contact not found"
                    });

                // 2️⃣ Clone contact (INCLUDING first_name + last_name ✅)
                var clonedContact = new Contact
                {
                    DataFileId = existingContact.DataFileId,

                    // ✅ NAME FIELDS (IMPORTANT)
                    first_name = existingContact.first_name,
                    last_name = existingContact.last_name,
                    full_name = existingContact.full_name,

                    // Other fields
                    email = existingContact.email,
                    website = existingContact.website,
                    company_name = existingContact.company_name,
                    job_title = existingContact.job_title,
                    linkedin_url = existingContact.linkedin_url,
                    country_or_address = existingContact.country_or_address,
                    email_subject = existingContact.email_subject,
                    email_body = existingContact.email_body,
                    CompanyTelephone = existingContact.CompanyTelephone,
                    CompanyLinkedInURL = existingContact.CompanyLinkedInURL,
                    CompanyIndustry = existingContact.CompanyIndustry,
                    CompanyEmployeeCount = existingContact.CompanyEmployeeCount,
                    linkedIninformation = existingContact.linkedIninformation,
                    web_search_data = existingContact.web_search_data,

                    created_at = DateTime.UtcNow,
                    updated_at = DateTime.UtcNow,
                    email_sent_at = null
                };

                // 3️⃣ Save new contact
                _context.contacts.Add(clonedContact);
                await _context.SaveChangesAsync();

                // 4️⃣ Response
                return Ok(new
                {
                    success = true,
                    message = "Contact cloned successfully",
                    originalContactId = contactId,
                    newContactId = clonedContact.id,
                    dataFileId = clonedContact.DataFileId
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "Error while cloning contact",
                    error = ex.Message
                });
            }
        }

        [HttpPost("contacts/delete-linkedin-info")]
        public async Task<IActionResult> DeleteLinkedInInfoBulk(int contactId)
        {
            var contact = await _context.contacts
                .FirstOrDefaultAsync(x => x.id == contactId);

            if (contact == null)
                return NotFound("Contact not found");

            contact.linkedIninformation = null; // ✅ delete linkedin info
            contact.updated_at = DateTime.Now;

            await _context.SaveChangesAsync();

            return Ok("LinkedIn information deleted successfully");
        }

        [HttpGet("contact-by-id")]
        public async Task<IActionResult> GetContactById([FromQuery] int contactId, [FromQuery] int clientId)
        {
            try
            {
                var contact = await _context.contacts
                    .Include(c => c.data_file)
                    .FirstOrDefaultAsync(c => c.id == contactId && c.data_file.client_id == clientId);

                if (contact == null)
                {
                    return NotFound(new { message = "Contact not found" });
                }

                // Custom fields
                var customFields = await (
                    from value in _context.contact_custom_field_values
                    join field in _context.crm_custom_fields
                        on value.field_id equals field.id
                    where value.contact_id == contactId
                    select new
                    {
                        field.field_name,
                        value.value
                    }
                ).ToDictionaryAsync(x => x.field_name, x => x.value);

                // Return SAFE object (no circular reference)
                var result = new
                {
                    contact.id,
                    contact.full_name,
                    contact.first_name,
                    contact.last_name,
                    contact.email,
                    contact.website,
                    contact.company_name,
                    contact.job_title,
                    contact.linkedin_url,
                    contact.country_or_address,
                    contact.email_subject,
                    contact.email_body,
                    contact.CompanyTelephone,
                    contact.CompanyEmployeeCount,
                    contact.CompanyIndustry,
                    contact.CompanyLinkedInURL,
                    contact.linkedIninformation,
                    contact.created_at,
                    contact.updated_at,
                    contact.web_search_data,
                    customFields
                };

                return Ok(result);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    message = "Error fetching contact",
                    error = ex.Message
                });
            }
        }



        //private async Task<string> BuildEmailThreadAsync(int clientId, int datafileid)
        //{
        //    var logs = await _context.EmailLogs
        //        .Where(x => x.ClientId == clientId && x.DataFileId == datafileid)
        //        .OrderByDescending(x => x.SentAt)
        //        .ToListAsync();

        //    if (!logs.Any())
        //        return "";

        //    StringBuilder sb = new StringBuilder();

        //    foreach (var log in logs)
        //    {
        //        sb.AppendLine("-----Original Message-----");
        //        //sb.AppendLine($"From: {log.FromEmail}");
        //        sb.AppendLine($"Sent: {log.SentAt}");
        //        sb.AppendLine($"To: {log.ToEmail}");
        //        sb.AppendLine($"Subject: {log.Subject}");
        //        sb.AppendLine();
        //        sb.AppendLine(log.Body);
        //        sb.AppendLine();
        //    }

        //    return sb.ToString();
        //}

        [HttpPost("updatetracking")]
        public async Task<IActionResult> UpdateCampaign([FromQuery] int clientId, [FromQuery] bool IsTracking)
        {
            try
            {
                var tracking = await _context.ClientDetails.FirstOrDefaultAsync(x => x.Id == clientId);
                // Update campaign properties
                tracking.IsTracking = IsTracking;
                // Update in database
                _context.ClientDetails.Update(tracking);
                await _context.SaveChangesAsync();

                return Ok("tracking updated successfully");
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { Message = "An error occurred while updating the campaign", Error = ex.Message });
            }
        }

        [HttpGet("tracking-by-id")]
        public async Task<IActionResult> GetTrackingById([FromQuery] int clientId)
        {
            try
            {
                var tracking = await _context.ClientDetails
                    .Where(c => c.Id == clientId)
                    .Select(c => new
                    {
                        c.IsTracking,
                        c.BounceBack
                    })
                    .FirstOrDefaultAsync();

                if (tracking == null)
                {
                    return NotFound(new { message = "Client not found" });
                }

                return Ok(new
                {
                    clientId = clientId,
                    isTracking = tracking.IsTracking,
                    bounceBack = tracking.BounceBack
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Error fetching tracking status" });
            }
        }

        [HttpGet("rfc-unsubscribe-by-id")]
        public async Task<IActionResult> GetRfcUnsubscribeById([FromQuery] int clientId)
        {
            var client = await _context.ClientDetails
                .Where(c => c.Id == clientId)
                .Select(c => new { c.Id, c.IsRfcUnsubscribeAllowed })
                .FirstOrDefaultAsync();

            if (client == null)
            {
                return NotFound(new { message = "Client not found" });
            }

            return Ok(new
            {
                clientId = client.Id,
                isRfcUnsubscribeAllowed = client.IsRfcUnsubscribeAllowed
            });
        }

        [HttpPost("update-rfc-unsubscribe")]
        public async Task<IActionResult> UpdateRfcUnsubscribe(
            [FromQuery] int clientId,
            [FromQuery] bool isRfcUnsubscribeAllowed)
        {
            var client = await _context.ClientDetails
                .FirstOrDefaultAsync(c => c.Id == clientId);

            if (client == null)
            {
                return NotFound(new { message = "Client not found" });
            }

            client.IsRfcUnsubscribeAllowed = isRfcUnsubscribeAllowed;
            await _context.SaveChangesAsync();

            return Ok(new
            {
                clientId,
                isRfcUnsubscribeAllowed = client.IsRfcUnsubscribeAllowed
            });
        }

        [HttpPost("updatebounceback")]
        public async Task<IActionResult> UpdateBounceBack([FromQuery] int clientId, [FromQuery] bool bounceBack)
        {
            try
            {
                var client = await _context.ClientDetails.FirstOrDefaultAsync(x => x.Id == clientId);
                if (client == null)
                {
                    return NotFound(new { message = "Client not found" });
                }

                client.BounceBack = bounceBack;
                await _context.SaveChangesAsync();

                return Ok("bounce back updated successfully");
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { Message = "An error occurred while updating bounce back", Error = ex.Message });
            }
        }
        [HttpGet("full-tracking-data")]
        public async Task<IActionResult> GetFullTrackingData([FromQuery] int clientId, [FromQuery] int dataFileId)
        {
            try
            {
                var result = await _contactRepository.GetFullTrackingData(clientId, dataFileId);

                if (result == null ||
                   (!result.Contacts.Any() && !result.EmailTrackingLogs.Any() && !result.EmailLogs.Any()))
                {
                    return NotFound(new { message = "No data found" });
                }

                return Ok(result);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    message = "Something went wrong",
                    error = ex.Message
                });
            }
        }


        private const int UnsubscribeSystemViewId = -2;
        private static CrmView UnsubscribeSystemView(int clientId) => new CrmView
        {
            id = UnsubscribeSystemViewId,
            client_id = clientId,
            name = "Unsubscribed",
            description = "System view · All unsubscribed contacts. Updates automatically.",
            created_at = DateTime.UnixEpoch,
            use_all_datafiles = true,
            filters_json = "{\"logic\":\"AND\",\"conditions\":[{\"field\":\"unsubscribe\",\"operator\":\"equals\",\"value\":\"Yes\"}]}"
        };

        private IQueryable<Contact> UnsubscribeSystemContacts(int clientId) =>
            _context.contacts.AsNoTracking().Where(c =>
                _context.UnsubscribedContacts.Any(u => u.ClientId == clientId &&
                    (u.ContactId == c.id || (c.email != null && u.Email == c.email &&
                        _context.data_files.Any(df => df.id == c.DataFileId && df.client_id == clientId)))));

        [HttpGet("view-by-id")]
        public async Task<IActionResult> GetViewById([FromQuery] int clientId, [FromQuery] int viewId)
        {
            if (viewId == UnsubscribeSystemViewId)
                return Ok(new { id = viewId, name = "Unsubscribed", isSystem = true,
                    description = UnsubscribeSystemView(clientId).description,
                    filters_json = UnsubscribeSystemView(clientId).filters_json,
                    use_all_datafiles = true, dataFileIds = Array.Empty<int>(),
                    segmentIds = Array.Empty<int>(), excludedDataFileIds = Array.Empty<int>() });
            var view = await _context.crm_views
                .Where(v => v.id == viewId && v.client_id == clientId)
                .Select(v => new
                {
                    v.id,
                    v.name,
                    v.description,
                    v.created_at,
                    v.filters_json,
                    v.category_id,
                    v.use_all_datafiles,
                    v.sort_key,
                    v.sort_direction,

                    dataFileIds = _context.crm_view_datafiles
                        .Where(x => x.view_id == v.id)
                        .Select(x => x.datafile_id)
                        .ToList(),

                    excludedDataFileIds = _context.crm_view_excluded_datafiles
                        .Where(x => x.view_id == v.id)
                        .Select(x => x.datafile_id)
                        .ToList(),

                    segmentIds = _context.crm_view_segments
                        .Where(x => x.view_id == v.id)
                        .Select(x => x.segment_id)
                        .ToList()
                })
                .FirstOrDefaultAsync();

            if (view == null)
                return NotFound("View not found");

            return Ok(view);
        }


        [HttpPost("create-view")]
        public async Task<IActionResult> CreateView([FromBody] CreateViewDto dto)
        {
            if (dto.SortKey?.Length > 200 ||
                dto.SortDirection != null &&
                !string.Equals(dto.SortDirection, "asc", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(dto.SortDirection, "desc", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "Invalid view sort." });

            var strategy = _context.Database.CreateExecutionStrategy();

            return await strategy.ExecuteAsync<IActionResult>(async () =>
            {
                using var transaction = await _context.Database.BeginTransactionAsync();

                try
                {
                    var view = new CrmView
                    {
                        client_id = dto.ClientId,
                        name = dto.Name,
                        description = dto.Description,
                        filters_json = dto.FiltersJson,
                        created_at = DateTime.UtcNow,
                        use_all_datafiles = dto.UseAllDataFiles,
                        sort_key = dto.SortKey?.Trim(),
                        sort_direction = dto.SortKey == null ? null : dto.SortDirection?.ToLowerInvariant()
                    };

                    _context.crm_views.Add(view);
                    await _context.SaveChangesAsync();

                    if (!dto.UseAllDataFiles && dto.DataFileIds?.Any() == true)
                    {
                        var datafiles = dto.DataFileIds.Select(df => new CrmViewDatafile
                        {
                            view_id = view.id,
                            datafile_id = df
                        });

                        _context.crm_view_datafiles.AddRange(datafiles);
                    }

                    if (dto.UseAllDataFiles && dto.ExcludedDataFileIds?.Any() == true)
                    {
                        var excluded = dto.ExcludedDataFileIds.Select(df => new CrmViewExcludedDatafile
                        {
                            view_id = view.id,
                            datafile_id = df
                        });

                        _context.crm_view_excluded_datafiles.AddRange(excluded);
                    }

                    if (dto.SegmentIds?.Any() == true)
                    {
                        var segments = dto.SegmentIds.Select(seg => new CrmViewSegment
                        {
                            view_id = view.id,
                            segment_id = seg
                        });

                        _context.crm_view_segments.AddRange(segments);
                    }

                    await _context.SaveChangesAsync();
                    await transaction.CommitAsync();

                    return Ok(view);
                }
                catch (Exception ex)
                {
                    await transaction.RollbackAsync();
                    return BadRequest(ex.Message);
                }
            });
        }
        [HttpGet("views-by-client")]
        public async Task<IActionResult> GetViewsByClient(int clientId)
        {
            var views = await _context.crm_views
                .Where(v => v.client_id == clientId)
                .Select(v => new
                {
                    v.id,
                    v.name,
                    v.description,
                    v.created_at,
                    v.category_id,
                    v.use_all_datafiles,
                    v.sort_key,
                    v.sort_direction,
                    v.cached_contact_count
                })
                .ToListAsync();

            var systemView = UnsubscribeSystemView(clientId);
            var response = views.Select(view => (object)new
            {
                view.id, view.name, view.description, view.created_at,
                view.category_id, view.use_all_datafiles, view.sort_key, view.sort_direction,
                contactCount = view.cached_contact_count
            }).ToList();
            response.Insert(0, new { systemView.id, systemView.name, systemView.description,
                isSystem = true, use_all_datafiles = true, systemView.filters_json,
                contactCount = await UnsubscribeSystemContacts(clientId).CountAsync() });
            return Ok(response);
        }

        [HttpPost("view-sort")]
        public async Task<IActionResult> SaveViewSort([FromBody] SaveViewSortRequest dto)
        {
            if (dto.ClientId <= 0 || dto.ViewId <= 0 || string.IsNullOrWhiteSpace(dto.SortKey) ||
                dto.SortKey.Length > 200 ||
                !string.Equals(dto.SortDirection, "asc", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(dto.SortDirection, "desc", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "A valid client, view, sort key and direction are required." });

            var view = await _context.crm_views.FirstOrDefaultAsync(v =>
                v.id == dto.ViewId && v.client_id == dto.ClientId);
            if (view == null) return NotFound(new { message = "View not found." });

            view.sort_key = dto.SortKey.Trim();
            view.sort_direction = dto.SortDirection!.ToLowerInvariant();
            await _context.SaveChangesAsync();
            return Ok(new { view.sort_key, view.sort_direction });
        }

        [HttpPost("delete-view")]
        public async Task<IActionResult> DeleteView(int viewId)
        {
            if (viewId == UnsubscribeSystemViewId)
                return BadRequest("System views cannot be deleted.");
            try
            {
                var view = await _context.crm_views
                    .FirstOrDefaultAsync(v => v.id == viewId);

                if (view == null)
                    return NotFound();

                _context.crm_view_datafiles.RemoveRange(
                    _context.crm_view_datafiles.Where(x => x.view_id == viewId));

                _context.crm_view_segments.RemoveRange(
                    _context.crm_view_segments.Where(x => x.view_id == viewId));

                _context.crm_view_excluded_datafiles.RemoveRange(
                    _context.crm_view_excluded_datafiles.Where(x => x.view_id == viewId));

                await _context.favorite_collections.Where(item =>
                    item.client_id == view.client_id && item.item_type == "view" && item.item_id == viewId)
                    .ExecuteDeleteAsync();
                _context.crm_views.Remove(view);

                await _context.SaveChangesAsync();

                return Ok("View deleted");
            }
            catch (Exception ex)
            {
                return BadRequest(ex.Message);
            }
        }
        [HttpPost("update-view")]
        public async Task<IActionResult> UpdateView([FromBody] UpdateViewDto dto)
        {
            if (dto.ViewId == UnsubscribeSystemViewId)
                return BadRequest("System views cannot be edited.");
            try
            {
                var view = await _context.crm_views
                    .FirstOrDefaultAsync(v => v.id == dto.ViewId);

                if (view == null)
                    return NotFound("View not found");

                // Update main fields
                view.name = dto.Name;
                view.description = dto.Description;
                view.filters_json = dto.FiltersJson;
                view.use_all_datafiles = dto.UseAllDataFiles;

                // Remove existing mappings
                var existingDatafiles = _context.crm_view_datafiles
                    .Where(x => x.view_id == dto.ViewId);

                var existingExcluded = _context.crm_view_excluded_datafiles
                    .Where(x => x.view_id == dto.ViewId);

                var existingSegments = _context.crm_view_segments
                    .Where(x => x.view_id == dto.ViewId);

                _context.crm_view_datafiles.RemoveRange(existingDatafiles);
                _context.crm_view_excluded_datafiles.RemoveRange(existingExcluded);
                _context.crm_view_segments.RemoveRange(existingSegments);

                // Insert new mappings
                if (dto.UseAllDataFiles)
                {
                    if (dto.ExcludedDataFileIds?.Any() == true)
                    {
                        var excluded = dto.ExcludedDataFileIds.Select(df =>
                            new CrmViewExcludedDatafile
                            {
                                view_id = dto.ViewId,
                                datafile_id = df
                            });

                        await _context.crm_view_excluded_datafiles.AddRangeAsync(excluded);
                    }
                }
                else
                {
                    if (dto.DataFileIds?.Any() == true)
                    {
                        var datafiles = dto.DataFileIds.Select(df =>
                            new CrmViewDatafile
                            {
                                view_id = dto.ViewId,
                                datafile_id = df
                            });

                        await _context.crm_view_datafiles.AddRangeAsync(datafiles);
                    }
                }

                if (dto.SegmentIds?.Any() == true)
                {
                    var segments = dto.SegmentIds.Select(seg =>
                        new CrmViewSegment
                        {
                            view_id = dto.ViewId,
                            segment_id = seg
                        });

                    await _context.crm_view_segments.AddRangeAsync(segments);
                }

                await _context.SaveChangesAsync();

                return Ok("View updated successfully");
            }
            catch (Exception ex)
            {
                return BadRequest(ex.Message);
            }
        }

        public class FlexibleStringConverter : JsonConverter<string?>
        {
            public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.String:
                        return reader.GetString();

                    case JsonTokenType.Number:
                        return reader.TryGetInt64(out var l)
                            ? l.ToString(CultureInfo.InvariantCulture)
                            : reader.GetDouble().ToString(CultureInfo.InvariantCulture);

                    case JsonTokenType.True:
                        return "true";

                    case JsonTokenType.False:
                        return "false";

                    case JsonTokenType.Null:
                        return null;

                    case JsonTokenType.StartArray:
                    case JsonTokenType.StartObject:
                        using (var doc = JsonDocument.ParseValue(ref reader))
                            return doc.RootElement.GetRawText(); // fallback: raw JSON (e.g. ["Retail","Finance"])

                    default:
                        throw new JsonException($"Unexpected token {reader.TokenType} for string value.");
                }
            }

            public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
            {
                if (value is null)
                    writer.WriteNullValue();
                else
                    writer.WriteStringValue(value);
            }
        }

        [HttpPost("view-contacts")]
        public async Task<IActionResult> GetViewContacts([FromBody] ViewContactsRequest dto)
        {
            try
            {
                var totalTimer = System.Diagnostics.Stopwatch.StartNew();
                var queryTimer = System.Diagnostics.Stopwatch.StartNew();
                _context.Database.SetCommandTimeout(120);

                var isSystemView = dto.ViewId == UnsubscribeSystemViewId;
                var view = isSystemView ? UnsubscribeSystemView(dto.ClientId) : await _context.crm_views.AsNoTracking()
                    .FirstOrDefaultAsync(v => v.id == dto.ViewId && v.client_id == dto.ClientId);
                Console.WriteLine($"[View Contacts Timing] View: {queryTimer.ElapsedMilliseconds} ms");
                queryTimer.Restart();
                if (view == null)
                    return NotFound(new { success = false, message = "View not found" });

                // "Apply filters" in the view editor sends the filter the browser
                // has built but not saved yet. It is filtered here, over every
                // contact the view holds, because the browser only ever holds one
                // page of them - filtering that page locally hid rows that the
                // same filter matches elsewhere in the view.
                var effectiveFiltersJson = string.IsNullOrWhiteSpace(dto.FiltersJson)
                    ? view.filters_json
                    : dto.FiltersJson;

                FiltersPayload? payload = null;
                if (!string.IsNullOrWhiteSpace(effectiveFiltersJson))
                {
                    try
                    {
                        payload = JsonSerializer.Deserialize<FiltersPayload>(
                            effectiveFiltersJson,
                            new JsonSerializerOptions
                            {
                                PropertyNameCaseInsensitive = true,
                                Converters = { new FlexibleStringConverter() }
                            });
                    }
                    catch (Exception parseEx)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = string.IsNullOrWhiteSpace(dto.FiltersJson)
                                ? "Invalid filters_json saved for this view"
                                : "Invalid filtersJson sent with this request",
                            error = parseEx.Message
                        });
                    }
                }

                var validationError = TrackingFilterHelper.ValidateTrackingFilters(payload);
                if (!string.IsNullOrWhiteSpace(validationError))
                    return BadRequest(new { success = false, message = validationError });

                List<int> dataFileIds;
                if (view.use_all_datafiles)
                {
                    var all = await _context.data_files.AsNoTracking()
                        .Where(df => df.client_id == dto.ClientId).Select(df => df.id).ToListAsync();
                    var excluded = await _context.crm_view_excluded_datafiles.AsNoTracking()
                        .Where(x => x.view_id == view.id).Select(x => x.datafile_id).ToListAsync();
                    dataFileIds = all.Except(excluded).Distinct().ToList();
                }
                else
                {
                    dataFileIds = await _context.crm_view_datafiles.AsNoTracking()
                        .Where(x => x.view_id == view.id).Select(x => x.datafile_id).Distinct().ToListAsync();
                }

                var segmentIds = await _context.crm_view_segments.AsNoTracking()
                    .Where(x => x.view_id == view.id).Select(x => x.segment_id).Distinct().ToListAsync();
                Console.WriteLine($"[View Contacts Timing] Sources ({dataFileIds.Count} files, {segmentIds.Count} segments): {queryTimer.ElapsedMilliseconds} ms");
                queryTimer.Restart();

                if (!isSystemView && !dataFileIds.Any() && !segmentIds.Any())
                {
                    if (dto.CountOnly) return Ok(new ViewContactCountResult(0));
                    return Ok(new { total = 0, page = dto.Page <= 0 ? 1 : dto.Page, pageSize = dto.PageSize <= 0 ? 0 : dto.PageSize, contacts = new List<object>() });
                }

                var query = _context.contacts.AsNoTracking();
                if (isSystemView)
                {
                    query = UnsubscribeSystemContacts(dto.ClientId);
                }
                else if (dataFileIds.Any() && segmentIds.Any())
                {
                    var segIds = _context.segmentContacts.AsNoTracking()
                        .Where(x => segmentIds.Contains(x.SegmentId)).Select(x => x.ContactId);
                    query = query.Where(c => (c.DataFileId.HasValue && dataFileIds.Contains(c.DataFileId.Value)) || segIds.Contains(c.id));
                }
                else if (dataFileIds.Any())
                {
                    query = query.Where(c => c.DataFileId.HasValue && dataFileIds.Contains(c.DataFileId.Value));
                }
                else
                {
                    var segIds = _context.segmentContacts.AsNoTracking()
                        .Where(x => segmentIds.Contains(x.SegmentId)).Select(x => x.ContactId);
                    query = query.Where(c => segIds.Contains(c.id));
                }

                if (dto.NotKrafted) query = query.Where(c => c.updated_at == null);
                if (dto.KraftedNotSent) query = query.Where(c => c.updated_at != null && c.email_sent_at == null);

                if (!string.IsNullOrWhiteSpace(dto.Search))
                {
                    var s = dto.Search.Trim();
                    query = query.Where(c =>
                        EF.Functions.Like(c.full_name ?? "", $"%{s}%") ||
                        EF.Functions.Like(c.email ?? "", $"%{s}%") ||
                        EF.Functions.Like(c.company_name ?? "", $"%{s}%") ||
                        EF.Functions.Like(c.job_title ?? "", $"%{s}%"));
                }

                var hasUnsubscribeFilter = isSystemView || TrackingFilterHelper.NormalizeGroups(payload)
                    .SelectMany(g => g.Conditions ?? new List<FilterConditionDto>())
                    .Any(c => TrackingFilterHelper.IsCompleteCondition(c) &&
                        string.Equals(c.Field?.Trim(), "unsubscribe", StringComparison.OrdinalIgnoreCase));
                if (!hasUnsubscribeFilter)
                    query = query.Where(c => string.IsNullOrEmpty(c.email) ||
                        !_context.UnsubscribedContacts.Any(u =>
                            u.ClientId == dto.ClientId && u.Email == c.email));

                var safePage = dto.Page <= 0 ? 1 : dto.Page;
                var requestedPageSize = dto.PageSize <= 0 ? 0 : Math.Min(dto.PageSize, 200);
                var filtersAppliedInDatabase = TryApplyViewFiltersInDatabase(
                    query, isSystemView ? null : payload, dto.ClientId, out var databaseFilteredQuery);
                if (dto.CountOnly && filtersAppliedInDatabase)
                    return Ok(new ViewContactCountResult(await databaseFilteredQuery.CountAsync()));
                int? databaseFilteredTotal = null;
                if (filtersAppliedInDatabase)
                {
                    query = await SortContactsAsync(databaseFilteredQuery, dto.ClientId, dto.SortBy, dto.SortDirection);
                    databaseFilteredTotal = await query.CountAsync();
                    if (requestedPageSize > 0)
                    {
                        query = query.Skip((safePage - 1) * requestedPageSize)
                            .Take(requestedPageSize);
                    }
                    Console.WriteLine($"[View Contacts Timing] SQL filters and count ({databaseFilteredTotal} matched): {queryTimer.ElapsedMilliseconds} ms");
                    queryTimer.Restart();
                }
                else
                {
                    var filterShape = string.Join(" | ",
                        TrackingFilterHelper.NormalizeGroups(payload).Select((group, groupIndex) =>
                            $"G{groupIndex + 1}({group.JoinWithPrevious ?? "AND"}): " +
                            string.Join(", ", (group.Conditions ?? new List<FilterConditionDto>())
                                .Where(TrackingFilterHelper.IsCompleteCondition)
                                .Select(condition => $"{condition.JoinWithPrevious ?? "AND"} {condition.Field} {condition.Operator}"))));
                    Console.WriteLine($"[View Contacts Timing] Complex filter compatibility path: {filterShape}");
                }

                // Lightweight projection: large generated/research payloads are
                // represented by existence flags only.
                if (!filtersAppliedInDatabase && !dto.CountOnly) query = await SortContactsAsync(query, dto.ClientId, dto.SortBy, dto.SortDirection);
                var contacts = await query.Select(c => new
                {
                    c.id,
                    c.DataFileId,
                    c.full_name,
                    c.first_name,
                    c.last_name,
                    c.email,
                    c.website,
                    c.company_name,
                    c.job_title,
                    c.linkedin_url,
                    c.country_or_address,
                    c.created_at,
                    c.updated_at,
                    c.email_sent_at,
                    c.CompanyTelephone,
                    c.CompanyEmployeeCount,
                    c.CompanyIndustry,
                    c.CompanyLinkedInURL,
                    unsubscribe = isSystemView || _context.UnsubscribedContacts.Any(u => u.ClientId == dto.ClientId && u.Email == c.email) ? "Yes" : "No",
                    hasLinkedInInfo = c.linkedIninformation != null && c.linkedIninformation != "",
                    hasWebSearchData = c.web_search_data != null && c.web_search_data != ""
                }).ToListAsync();
                Console.WriteLine($"[View Contacts Timing] Base contacts ({contacts.Count}): {queryTimer.ElapsedMilliseconds} ms");
                queryTimer.Restart();

                if (!contacts.Any())
                {
                    if (dto.CountOnly) return Ok(new ViewContactCountResult(0));
                    return Ok(new { total = 0, page = dto.Page <= 0 ? 1 : dto.Page, pageSize = dto.PageSize <= 0 ? 0 : dto.PageSize, contacts = new List<object>() });
                }

                var contactIds = contacts.Select(c => c.id).ToList();
                var contactIdSet = contactIds.ToHashSet();
                var contactEmails = contacts.Select(c => string.IsNullOrWhiteSpace(c.email) ? "" : c.email.Trim().ToLower())
                    .Where(x => x.Length > 0).Distinct().ToList();

                var notesSet = new HashSet<int>(
                    (await _context.Notes.AsNoTracking().Where(n => n.ClientId == dto.ClientId)
                        .Select(n => n.ContactId).Distinct().ToListAsync())
                    .Where(id => contactIdSet.Contains(id)));
                Console.WriteLine($"[View Contacts Timing] Notes ({notesSet.Count}): {queryTimer.ElapsedMilliseconds} ms");
                queryTimer.Restart();

                // A view filtered on an Audience Assurance score needs the
                // scores for every contact it could return, not just the page
                // it ends up returning — the score is what decides the page.
                // Loading them for the whole view is the expensive case, so it
                // only happens when the saved filter actually asks for one.
                var filtersOnValidation = ValidationFilterHelper.UsesValidationFields(payload);
                // Described as a query rather than as ids: a view can hold tens
                // of thousands of contacts, and this way the set never leaves
                // the database to come back as an IN clause.
                var validationsForFilter = filtersOnValidation
                    ? await LoadValidationsAsync(dto.ClientId, query.Select(c => c.id))
                    : new Dictionary<int, ContactValidation>();
                // Only the checks the saved filter names: counting one means
                // parsing its corrections blob for every contact in the view.
                var suggestionChecks = ValidationFilterHelper.SuggestionChecksUsed(payload);
                Console.WriteLine($"[View Contacts Timing] Filter validations ({validationsForFilter.Count}): {queryTimer.ElapsedMilliseconds} ms");
                queryTimer.Restart();

                var customValuesRaw = filtersAppliedInDatabase
                    ? await (
                        from v in _context.contact_custom_field_values.AsNoTracking()
                        join f in _context.crm_custom_fields.AsNoTracking() on v.field_id equals f.id
                        where f.client_id == dto.ClientId && contactIds.Contains(v.contact_id)
                        select new { v.contact_id, f.field_name, v.value }).ToListAsync()
                    : await (
                        from v in _context.contact_custom_field_values.AsNoTracking()
                        join f in _context.crm_custom_fields.AsNoTracking() on v.field_id equals f.id
                        where f.client_id == dto.ClientId
                        select new { v.contact_id, f.field_name, v.value }).ToListAsync();
                var customValues = filtersAppliedInDatabase
                    ? customValuesRaw
                    : customValuesRaw.Where(x => contactIdSet.Contains(x.contact_id)).ToList();
                Console.WriteLine($"[View Contacts Timing] Custom fields ({customValues.Count}, scanned {customValuesRaw.Count}): {queryTimer.ElapsedMilliseconds} ms");
                queryTimer.Restart();

                var customByContact = new Dictionary<int, Dictionary<string, object?>>();
                foreach (var row in customValues)
                {
                    if (string.IsNullOrWhiteSpace(row.field_name)) continue;
                    var fieldName = row.field_name.Trim();
                    if (!customByContact.TryGetValue(row.contact_id, out var fields))
                    {
                        fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                        customByContact[row.contact_id] = fields;
                    }
                    fields[fieldName] = row.value;
                }

                // Build filter objects (no bodies yet).
                var result = new List<object>();
                foreach (var c in contacts)
                {
                    var customFields = customByContact.TryGetValue(c.id, out var found)
                        ? found : new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    // Flat, alongside the contact's own columns, because the
                    // filter resolves a field by looking for a property of that
                    // name on the row. Null on every row when the filter does
                    // not mention them, which costs nothing: they are read by
                    // the filter only, never returned.
                    validationsForFilter.TryGetValue(c.id, out var validation);
                    var lastChecked = new[]
                    {
                        validation?.ContactFitCheckedAt,
                        validation?.DataIntegrityCheckedAt,
                        validation?.LiveContactCheckedAt,
                        validation?.EmailCheckedAt,
                        validation?.DataEnhancementCheckedAt
                    }.Where(date => date.HasValue).Max();
                    var suggestionCounts = ValidationFilterHelper.SuggestionCounts(
                        validation, suggestionChecks);
                    result.Add(new
                    {
                        c.id,
                        c.DataFileId,
                        c.full_name,
                        c.first_name,
                        c.last_name,
                        c.email,
                        c.website,
                        c.company_name,
                        c.job_title,
                        c.linkedin_url,
                        c.country_or_address,
                        c.created_at,
                        c.updated_at,
                        c.email_sent_at,
                        c.CompanyTelephone,
                        c.CompanyEmployeeCount,
                        c.CompanyIndustry,
                        c.CompanyLinkedInURL,
                        hasNotes = notesSet.Contains(c.id),
                        c.unsubscribe,
                        c.hasLinkedInInfo,
                        c.hasWebSearchData,
                        customFields,
                        contactFitConfidence = validation?.ContactFitConfidence,
                        dataIntegrityConfidence = validation?.DataIntegrityConfidence,
                        liveContactConfidence = validation?.LiveContactConfidence,
                        emailValidityConfidence = validation?.EmailValidityConfidence,
                        dataEnhancementConfidence = validation?.DataEnhancementConfidence,
                        contactFitCompanyVerdict = validation?.ContactFitCompanyVerdict,
                        contactFitRoleVerdict = validation?.ContactFitRoleVerdict,
                        liveContactCompanyVerdict = validation?.LiveContactCompanyVerdict,
                        liveContactTitleVerdict = validation?.LiveContactTitleVerdict,
                        insightsConfidence = validation?.InsightsConfidence,
                        insightsComments = validation?.InsightsComments,
                        insightsCheckedAt = validation?.InsightsCheckedAt,
                        insightsResultJson = validation?.InsightsResultJson,
                        isVerified = validation?.IsVerified,
                        lastChecked,
                        // Read by the filter only, like the scores above, and
                        // null unless the filter counts this check's
                        // corrections. Spelled out one by one because the row
                        // is anonymous: the engine looks for a property of the
                        // field's name, so nesting them would hide them.
                        suggestionCounts.ContactFitPendingSuggestions,
                        suggestionCounts.ContactFitDecidedSuggestions,
                        suggestionCounts.DataIntegrityPendingSuggestions,
                        suggestionCounts.DataIntegrityDecidedSuggestions,
                        suggestionCounts.LiveContactPendingSuggestions,
                        suggestionCounts.LiveContactDecidedSuggestions,
                        suggestionCounts.EmailValidityPendingSuggestions,
                        suggestionCounts.EmailValidityDecidedSuggestions,
                        suggestionCounts.EmailValiditySuggestedEmails,
                        suggestionCounts.DataEnhancementPendingSuggestions,
                        suggestionCounts.DataEnhancementDecidedSuggestions,
                        suggestionCounts.DataEnhancementNewDataSuggestions,
                        suggestionCounts.DataEnhancementChangedSuggestions
                    });
                }

                var trackingContext = await TrackingFilterHelper.BuildTrackingFilterContextAsync(
                    _context, dto.ClientId, payload, contactIds, contactEmails);
                var filtered = TrackingFilterHelper.ApplyFilters(
                    result, payload, trackingContext, await GetClientTimeZoneAsync(dto.ClientId));
                if (dto.CountOnly) return Ok(new ViewContactCountResult(filtered.Count));
                Console.WriteLine($"[View Contacts Timing] Tracking and filters ({filtered.Count} matched): {queryTimer.ElapsedMilliseconds} ms");
                queryTimer.Restart();

                var safePageSize = requestedPageSize <= 0
                    ? filtered.Count
                    : requestedPageSize;
                var pagedRaw = filtersAppliedInDatabase
                    ? filtered
                    : filtered.Skip((safePage - 1) * safePageSize).Take(safePageSize).ToList();

                // Now fetch email bodies ONLY for the contacts being returned.
                var pagedIds = pagedRaw.Select(p => (int)((dynamic)p).id).ToList();

                var bodyRows = await _context.contacts.AsNoTracking()
                    .Where(c => pagedIds.Contains(c.id))
                    .Select(c => new
                    {
                        c.id,
                        email_subject = dto.IncludeEmailContent ? c.email_subject : null,
                        email_body = dto.IncludeEmailContent ? c.email_body : null,
                        email_highlights = dto.IncludeEmailContent ? c.email_highlights : null,
                        c.updated_at,
                        c.email_sent_at,
                        validationRow = _context.contact_validations.AsNoTracking()
                            .FirstOrDefault(v => v.ClientId == dto.ClientId && v.ContactId == c.id)
                    })
                    .ToListAsync();
                Console.WriteLine($"[View Contacts Timing] Page details ({bodyRows.Count}, email content: {dto.IncludeEmailContent}): {queryTimer.ElapsedMilliseconds} ms");
                queryTimer.Restart();
                var bodyById = bodyRows.ToDictionary(x => x.id);

                var emailThreadByContactId = new Dictionary<int, string>();
                if (dto.IsFollowUp)
                {
                    var logs = await _context.EmailLogs.AsNoTracking()
                        .Where(x => x.ClientId == dto.ClientId && x.ContactId.HasValue && x.IsSuccess == true
                                    && pagedIds.Contains(x.ContactId.Value))
                        .OrderByDescending(x => x.SentAt).ToListAsync();
                    emailThreadByContactId = logs.GroupBy(x => x.ContactId!.Value).ToDictionary(g => g.Key, g =>
                    {
                        var sb = new StringBuilder();
                        foreach (var log in g)
                        {
                            sb.AppendLine("<hr style='border:0; border-top:0.5px solid #999; width:100%;' />");
                            sb.AppendLine($"<b>From:</b> {log.EmailSenderName} &lt;{log.SenderEmailId}&gt;<br/>");
                            sb.AppendLine($"<b>Sent:</b> {log.SentAt:dddd, MMMM d, yyyy h:mm tt}<br/>");
                            sb.AppendLine($"<b>To:</b> {log.EmailRecipientName} &lt;{log.ToEmail}&gt;<br/>");
                            sb.AppendLine($"<b>Subject:</b> {log.Subject}<br/><br/>");
                            sb.AppendLine($"{log.Body}<br/><br/>");
                        }
                        return sb.ToString();
                    });
                }

                // Only the page being returned, like the email bodies above —
                // a saved view can match tens of thousands of contacts.
                // Already loaded above when the filter needed them, and that
                // set covers every contact in the view — including this page.
                var pagedValidations = filtersOnValidation
                    ? validationsForFilter
                    : new Dictionary<int, ContactValidation>();
                Console.WriteLine($"[View Contacts Timing] Page validations included with bodies: {queryTimer.ElapsedMilliseconds} ms");

                // Only the page, like the bodies and the scores above. These
                // are not read by the saved filter, so they are loaded after
                // paging rather than for the whole view.
                var originalValuesByContact = await LoadOriginalValuesAsync(
                    dto.ClientId, pagedIds.ToList());

                var pagedContacts = pagedRaw.Select(p =>
                {
                    dynamic d = p;
                    int id = (int)d.id;
                    bodyById.TryGetValue(id, out var body);
                    string emailSubject = body?.email_subject ?? "";
                    string emailBody = body?.email_body ?? "";
                    if (dto.IsFollowUp)
                    {
                        if (body != null && body.updated_at < body.email_sent_at)
                            emailBody = "You have not krafted any email after sending the last email. Please kraft to continue.";
                        emailThreadByContactId.TryGetValue(id, out var oldThread);
                        emailBody = $"{emailBody}\n\n{oldThread}";
                    }
                    return new
                    {
                        id = d.id,
                        DataFileId = d.DataFileId,
                        full_name = d.full_name,
                        first_name = d.first_name,
                        last_name = d.last_name,
                        email = d.email,
                        website = d.website,
                        company_name = d.company_name,
                        job_title = d.job_title,
                        linkedin_url = d.linkedin_url,
                        country_or_address = d.country_or_address,
                        email_subject = emailSubject,
                        email_body = emailBody,
                        email_highlights = body?.email_highlights,
                        created_at = d.created_at,
                        updated_at = d.updated_at,
                        email_sent_at = d.email_sent_at,
                        CompanyTelephone = d.CompanyTelephone,
                        CompanyEmployeeCount = d.CompanyEmployeeCount,
                        CompanyIndustry = d.CompanyIndustry,
                        CompanyLinkedInURL = d.CompanyLinkedInURL,
                        hasNotes = d.hasNotes,
                        unsubscribe = d.unsubscribe,
                        hasLinkedInInfo = d.hasLinkedInInfo,
                        hasWebSearchData = d.hasWebSearchData,
                        customFields = d.customFields,
                        originalValues = originalValuesByContact.TryGetValue(id, out var originals)
                            ? originals
                            : ContactOriginalValues.Empty(),
                        validation = filtersOnValidation
                            ? ValidationColumnsFor(pagedValidations, id)
                            : ValidationColumnsFor(body?.validationRow)
                    };
                }).ToList();

                Console.WriteLine($"[View Contacts Timing] TOTAL: {totalTimer.ElapsedMilliseconds} ms");

                return Ok(new
                {
                    total = databaseFilteredTotal ?? filtered.Count,
                    page = safePage,
                    pageSize = safePageSize,
                    contacts = pagedContacts
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "An unexpected server error occurred.", error = ex.Message });
            }
        }


        [HttpGet("get-contact-columns")]
        public async Task<IActionResult> GetContactColumns(int clientId)
        {
            var result = await _contactRepository.GetContactColumnsWithCustomFields(clientId);

            return Ok(new
            {
                success = true,
                data = result
            });
        }

        [HttpPost("upload-datafile")]
        public async Task<IActionResult> UploadDataFile([FromBody] DataFileDto request)
        {
            try
            {
                if (request.clientId <= 0)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "clientId is required"
                    });
                }

                var dataFile = new DataFile
                {
                    client_id = request.clientId,
                    name = request.name,
                    data_file_name = request.dataFileName,
                    description = request.description,
                    created_at = DateTime.UtcNow
                };

                _context.data_files.Add(dataFile);
                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = "DataFile created successfully",
                    dataFileId = dataFile.id
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "DataFile creation failed",
                    error = ex.InnerException?.Message ?? ex.Message
                });
            }
        }

        [HttpPost("bulk-update-field")]
        public async Task<IActionResult> BulkUpdateField([FromBody] BulkUpdateFieldDto dto)
        {
            if (!dto.IsCustom && string.Equals(dto.FieldName, "email", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(User.FindFirst("UserId")?.Value, out var accountId) || accountId <= 0)
                    return Unauthorized();

                if (dto.ClientId <= 0 || dto.ContactIds is not { Count: > 0 })
                    return BadRequest(new { message = "Select contacts before updating Email." });

                if (dto.ClientId != accountId && !await _context.ClientDetails.AsNoTracking()
                    .AnyAsync(client => client.Id == accountId && client.IsAdmin))
                    return Forbid();

                var email = dto.Value?.Trim();
                if (!string.IsNullOrEmpty(email) &&
                    (email.Length > 320 || !System.Net.Mail.MailAddress.TryCreate(email, out var address) ||
                     !string.Equals(address.Address, email, StringComparison.OrdinalIgnoreCase)))
                    return BadRequest(new { message = "Enter a valid email address or choose Clear value." });
            }

            var result = await _contactRepository.BulkUpdateFieldAsync(dto);
            if (!result)
                return BadRequest(new { success = false, message = "Some selected contacts could not be updated." });

            return Ok(new
            {
                success = result,
                message = "Field updated successfully"
            });
        }





        [HttpGet("get-contact-by-id")]
        public async Task<IActionResult> GetContactByContactId([FromQuery] int contactId)
        {
            if (contactId <= 0)
                return BadRequest(new { success = false, message = "Invalid contactId" });

            var contact = await _context.contacts
                .Where(c => c.id == contactId)
                .Select(c => new
                {
                    c.id,
                    c.full_name,
                    c.first_name,
                    c.last_name,
                    c.email,
                    c.company_name,
                })
                .FirstOrDefaultAsync();

            if (contact == null)
                return NotFound(new { success = false, message = $"Contact with ID {contactId} not found" });

            var note = await _context.Notes
                .Where(n => n.ContactId == contactId)
                .OrderByDescending(n => n.IsPin)
                .ThenByDescending(n => n.CreatedAt)
                .Select(n => new
                {
                    n.Id,
                    n.Note,
                })
                .FirstOrDefaultAsync();

            return Ok(new
            {
                success = true,
                data = new
                {
                    contact,
                    note
                }
            });
        }

        [HttpGet("email-conversation-context")]
        public async Task<IActionResult> GetEmailConversationContextApi(int clientId, int contactId)
        {
            try
            {
                var result = await _contactRepository.GetEmailConversationContextAsync(clientId, contactId);

                if (result == null)
                    return NotFound("Contact not found");

                return Ok(result);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error in email-conversation-context. ClientId={ClientId}, ContactId={ContactId}", clientId, contactId);
                return StatusCode(500, ex.Message);
            }
        }

        [HttpGet("kraft-done")]
        public async Task<IActionResult> GetKraftDone([FromQuery] int clientId)
        {
            if (clientId <= 0)
                return BadRequest("clientId is required.");

            var kraftDone = await _context.contacts
                .Include(c => c.data_file)
                .AnyAsync(c => c.data_file.client_id == clientId && c.updated_at != null);

            return Ok(new { kraftDone });
        }

        [HttpPost("create-signature")]
        public async Task<IActionResult> CreateSignature([FromBody] CreateEmailSignatureDto dto)
        {
            var result = await _contactRepository.CreateSignature(dto);

            if (!result.Success)
                return BadRequest(result);

            return Ok(result);
        }

        [HttpGet("email-accounts/{clientId}")]
        public async Task<IActionResult> GetEmailAccounts(int clientId)
        {
            var result = await _contactRepository.GetEmailAccounts(clientId);

            return Ok(result);
        }

        [HttpGet("signatures/{clientId}")]
        public async Task<IActionResult> GetSignatures(int clientId)
        {
            var result = await _contactRepository.GetSignatures(clientId);

            return Ok(result);
        }

        [HttpGet("Single_signatures/{clientId}")]
        public async Task<IActionResult> GetSingleSignatures(int clientId, int InboxId, string Provider, string Mathod)
        {
            var result = await _contactRepository.GetSingleSignatures(clientId, InboxId, Provider, Mathod);

            return Ok(result);
        }

        [HttpPost("update-signature")]
        public async Task<IActionResult> UpdateSignature([FromBody] UpdateEmailSignatureDto model)
        {
            var result = await _contactRepository.UpdateSignature(model);

            if (!result.Success)
                return BadRequest(result);

            return Ok(result);
        }

        [HttpPost("delete-signature")]
        public async Task<IActionResult> DeleteSignature(int id, int clientId)
        {
            var result = await _contactRepository.DeleteSignature(id, clientId);

            if (!result.Success)
                return BadRequest(result);

            return Ok(result);
        }


        [HttpGet("contact-engagement/{contactId}")]
        public async Task<IActionResult> GetContactEngagement(int contactId)
        {
            // 1. Contact ke sent tracking ids
            var sentTrackingIds = await _context.EmailLogs
                .Where(el =>
                    el.ContactId == contactId &&
                    !el.IsDeleted &&
                    el.TrackingId != null)
                .Select(el => el.TrackingId)
                .Distinct()
                .ToListAsync();

            if (!sentTrackingIds.Any())
            {
                return Ok(new
                {
                    ContactId = contactId,
                    SentCount = 0,
                    OpenCount = 0,
                    ClickCount = 0,
                    BounceBackCount = 0,
                    AutoReplyCount = 0
                });
            }

            // 2. Bounce from EmailBounces table
            var bouncedFromBounceTable = await _context.EmailBounces
                .Where(b =>
                    b.TrackingId != null &&
                    sentTrackingIds.Contains(b.TrackingId))
                .Select(b => b.TrackingId)
                .Distinct()
                .ToListAsync();

            // 3. Bounce from EmailLogs flag
            var bouncedFromEmailLogs = await _context.EmailLogs
                .Where(el =>
                    el.ContactId == contactId &&
                    !el.IsDeleted &&
                    el.TrackingId != null &&
                    el.IsBounced == true)
                .Select(el => el.TrackingId)
                .Distinct()
                .ToListAsync();

            var bouncedTrackingIds = bouncedFromBounceTable
                .Union(bouncedFromEmailLogs)
                .Distinct()
                .ToList();

            // 4. Open count, bounce wale exclude
            var openCount = await _context.EmailTrackingLogs
                .Where(t =>
                    t.ContactId == contactId &&
                    t.EventType == "Open" &&
                    t.TrackingId != null &&
                    sentTrackingIds.Contains(t.TrackingId) &&
                    !bouncedTrackingIds.Contains(t.TrackingId))
                .Select(t => t.TrackingId)
                .Distinct()
                .CountAsync();

            // 5. Click count, bounce wale exclude
            var clickCount = await _context.EmailTrackingLogs
                .Where(t =>
                    t.ContactId == contactId &&
                    t.EventType == "Click" &&
                    t.TrackingId != null &&
                    sentTrackingIds.Contains(t.TrackingId) &&
                    !bouncedTrackingIds.Contains(t.TrackingId))
                .Select(t => t.TrackingId)
                .Distinct()
                .CountAsync();

            var autoReplyCount = await _context.EmailReplies
                .AsNoTracking()
                .CountAsync(reply => reply.ContactId == contactId && reply.IsAutoReply);

            var result = new
            {
                ContactId = contactId,

                SentCount = sentTrackingIds.Count,

                OpenCount = openCount,

                ClickCount = clickCount,

                BounceBackCount = bouncedTrackingIds.Count,

                AutoReplyCount = autoReplyCount
            };

            return Ok(result);
        }

        [HttpGet("unsubscribed-emails-by-client")]
        public async Task<IActionResult> GetUnsubscribedEmailsByClient([FromQuery] int clientId)
        {
            var emails = await _context.UnsubscribedContacts
                .AsNoTracking()
                .Where(uc => uc.ClientId == clientId && uc.Email != null)
                .Select(uc => uc.Email!)
                .Distinct()
                .ToListAsync();

            return Ok(emails); // plain string[]; the frontend also accepts { emails: [...] }
        }

        [HttpGet("GenerateLink")]
        public async Task<IActionResult> GenerateLink(string companyName,int clientId, int contactId,string email)
        {
            try
            {
                var link = await _unsubscribeRepository
                        .GenerateUnsubscribeLinkAsync(
                            companyName,
                            clientId,
                            contactId,
                            email);

                return Ok(new
                {
                    success = true,
                    unsubscribeLink = link
                });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new
                {
                    success = false,
                    message = ex.Message
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message
                });
            }
        }

        [HttpGet("/{companySlug}/unsubscribe")]
        public IActionResult RedirectToUnsubscribePage(string companySlug, [FromQuery] string token)
        {
            if (string.IsNullOrWhiteSpace(companySlug))
                return BadRequest("Company is required.");

            if (string.IsNullOrWhiteSpace(token))
                return BadRequest("Token is required.");

            var redirectUrl =
                $"https://www.app.pitchkraft.ai/unsubscribe" +
                $"?company={Uri.EscapeDataString(companySlug)}" +
                $"&token={Uri.EscapeDataString(token)}";

            return Redirect(redirectUrl);
        }


        [HttpPost("UnsubscribeByToken")]
        public async Task<IActionResult> UnsubscribeByToken([FromQuery] string token)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Token is required."
                });
            }

            var result = await _contactRepository.UnsubscribeAsync(token: token,
                notificationSource: NotificationSource.UnsubscribeByToken);

            if (!result)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Invalid or expired unsubscribe token."
                });
            }

            return Ok(new
            {
                success = true,
                message = "Unsubscribed successfully."
            });
        }

        [HttpGet("contact-list-categories")]
        public async Task<IActionResult> GetContactListCategories([FromQuery] int clientId, [FromQuery] string type = "list")
        {
            if (clientId <= 0 || (type != "list" && type != "view"))
                return BadRequest(new { message = "Valid client ID and category type are required." });
            var categories = await _context.contact_list_categories.AsNoTracking()
                .Where(category => category.client_id == clientId && category.category_type == type)
                .OrderBy(category => category.name)
                .Select(category => new { category.id, category.name })
                .ToListAsync();
            return Ok(categories);
        }

        public class SaveCategoryRequest
        {
            public int? Id { get; set; }
            public string? Name { get; set; }
            public List<int>? ListIds { get; set; }
        }

        [HttpPost("contact-list-categories")]
        public async Task<IActionResult> SaveContactListCategory([FromQuery] int clientId,
            [FromBody] SaveCategoryRequest request, [FromQuery] string type = "list")
        {
            if (clientId <= 0 || (type != "list" && type != "view"))
                return BadRequest(new { message = "Valid client ID and category type are required." });
            var name = request?.Name?.Trim();
            var listIds = request?.ListIds?.Distinct().ToArray();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || listIds == null ||
                listIds.Any(id => id <= 0) || request!.Id < 0)
                return BadRequest(new { message = "Enter a category name and valid lists." });

            try
            {
                return await _context.Database.CreateExecutionStrategy().ExecuteAsync<IActionResult>(async () =>
                {
                    await using var transaction = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                    var category = request.Id.HasValue
                        ? await _context.contact_list_categories.FirstOrDefaultAsync(item =>
                            item.id == request.Id && item.client_id == clientId && item.category_type == type)
                        : new ContactListCategory { client_id = clientId, category_type = type, created_at = DateTime.UtcNow };
                    if (category == null) return NotFound(new { message = "Category not found." });
                    if (await _context.contact_list_categories.AnyAsync(item => item.client_id == clientId &&
                        item.category_type == type &&
                        item.name == name && item.id != category.id))
                        return Conflict(new { message = "Category name already exists." });

                    List<CrmView>? views = null;
                    List<DataFile>? lists = null;
                    if (type == "view")
                    {
                        views = await _context.crm_views.Where(view => view.client_id == clientId &&
                            listIds.Contains(view.id)).ToListAsync();
                        if (views.Count != listIds.Length || views.Any(view =>
                            view.category_id.HasValue && view.category_id != category.id))
                            return Conflict(new { message = "Select only unassigned views." });
                    }
                    else
                    {
                        lists = await _context.data_files.Where(file => file.client_id == clientId &&
                            listIds.Contains(file.id)).ToListAsync();
                        if (lists.Count != listIds.Length || lists.Any(file =>
                            file.name == "All manually added contacts" ||
                            file.name == "Contacts involved in conversations" ||
                            (file.category_id.HasValue && file.category_id != category.id)) ||
                            await _context.website_api_keys.AnyAsync(item => listIds.Contains(item.data_file_id)))
                            return Conflict(new { message = "Select only unassigned, manually added lists." });

                    }

                    category.name = name;
                    if (!request.Id.HasValue) _context.contact_list_categories.Add(category);
                    await _context.SaveChangesAsync();
                    if (views != null)
                    {
                        await _context.crm_views.Where(view => view.client_id == clientId &&
                            view.category_id == category.id && !listIds.Contains(view.id))
                            .ExecuteUpdateAsync(update => update.SetProperty(view => view.category_id, (int?)null));
                        foreach (var view in views) view.category_id = category.id;
                    }
                    else if (lists != null)
                    {
                        await _context.data_files.Where(file => file.client_id == clientId &&
                            file.category_id == category.id && !listIds.Contains(file.id))
                            .ExecuteUpdateAsync(update => update.SetProperty(file => file.category_id, (int?)null));
                        foreach (var list in lists) list.category_id = category.id;
                    }

                    await _context.SaveChangesAsync();
                    await transaction.CommitAsync();
                    return Ok(new { category.id, category.name });
                });
            }
            catch (DbUpdateException)
            {
                return Conflict(new { message = "Category name already exists." });
            }
        }

        [HttpPost("contact-list-categories/{id:int}/delete")]
        public async Task<IActionResult> DeleteContactListCategory([FromQuery] int clientId, int id,
            [FromQuery] string type = "list")
        {
            if (clientId <= 0 || (type != "list" && type != "view"))
                return BadRequest(new { message = "Valid client ID and category type are required." });
            return await _context.Database.CreateExecutionStrategy().ExecuteAsync<IActionResult>(async () =>
            {
                await using var transaction = await _context.Database.BeginTransactionAsync();
                var category = await _context.contact_list_categories.FirstOrDefaultAsync(item =>
                    item.id == id && item.client_id == clientId && item.category_type == type);
                if (category == null) return NotFound();
                if (type == "view")
                    await _context.crm_views.Where(view => view.client_id == clientId && view.category_id == id)
                        .ExecuteUpdateAsync(update => update.SetProperty(view => view.category_id, (int?)null));
                else
                    await _context.data_files.Where(file => file.client_id == clientId && file.category_id == id)
                        .ExecuteUpdateAsync(update => update.SetProperty(file => file.category_id, (int?)null));
                _context.contact_list_categories.Remove(category);
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
                return NoContent();
            });
        }

        [HttpPost("OneClick")]
        public async Task<IActionResult> OneClickUnsubscribe([FromQuery] string token)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Token is required."
                });
            }

            var response = await _contactRepository
                .UnsubscribeAsync(token: token, notificationSource: NotificationSource.OneClick);

            if (!response)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Invalid or expired unsubscribe token."
                });
            }

            return Ok();
        }
    }

}

