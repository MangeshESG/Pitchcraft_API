using MailKit.Net.Imap;
using MailKit.Search;
using MailKit;
using PitchGenApi.Database;
using PitchGenApi.Interfaces;
using PitchGenApi.Model;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;
using System.Net.Http.Headers;
using System.Text;
using MimeKit;
using PitchGenApi.Model.DTOs;
using PitchGenApi.Helpers;
using Org.BouncyCastle.Crypto.Macs;

public class InboxEmailSyncService : IInboxEmailSyncService
{
    private readonly AppDbContext _context;
    private readonly EmailSendingHelper _emailSending;
    private readonly IInboxRepository _inboxRepository;
    private readonly ContactRepository _contact;
    private readonly IEmailPatternService _patterns;


    public InboxEmailSyncService(AppDbContext context, EmailSendingHelper emailSending, IInboxRepository inboxRepository, ContactRepository contact, IEmailPatternService patterns)
    {
        _context = context;
        _emailSending = emailSending;
        _inboxRepository = inboxRepository;
        _contact = contact;
        _patterns = patterns;
    }

    private string NormalizeMessageId(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        value = value.Trim();

        // remove duplicate brackets/spaces
        value = value.Replace("<", "").Replace(">", "").Trim();

        return $"<{value}>";
    }

    /// <summary>
    /// Reads a string out of a dynamic Newtonsoft JSON node, walking the given
    /// property path. A JSON null (JValue.Null) is NOT a CLR null, so the usual
    /// <c>node.a?.b ?? ""</c> pattern silently produces a null string (or throws
    /// on member access). This returns "" for missing / null / non-object nodes.
    /// </summary>
    private static string JsonStr(object node, params string[] path)
    {
        var token = node as Newtonsoft.Json.Linq.JToken;

        if (token == null)
            return node?.ToString() ?? "";

        foreach (var name in path)
        {
            if (token is Newtonsoft.Json.Linq.JObject obj)
                token = obj[name];
            else
                return "";

            if (token == null)
                return "";
        }

        if (token.Type == Newtonsoft.Json.Linq.JTokenType.Null ||
            token.Type == Newtonsoft.Json.Linq.JTokenType.Undefined)
            return "";

        return token.ToString();
    }

    // =========================================
    // RECIPIENT LISTS (To / Cc)
    // =========================================
    // Stored comma separated so the inbox can show a Cc line and Reply all can
    // copy everyone in. Bcc is deliberately absent: a received message never
    // carries one.

    /// <summary>Longest list we keep; the column is nvarchar(max) but a
    /// thousand-address header is spam, not something to reply to.</summary>
    private const int MaxRecipientListLength = 4000;

    private static string? TrimRecipientList(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        value = value.Trim();

        return value.Length <= MaxRecipientListLength
            ? value
            : value.Substring(0, MaxRecipientListLength);
    }

    /// <summary>IMAP/SMTP: MimeKit address list to "a@x.com, b@y.com".</summary>
    private static string? FormatAddressList(InternetAddressList? addresses)
    {
        if (addresses == null || addresses.Count == 0)
            return null;

        var list = addresses.Mailboxes
            .Select(mailbox => mailbox.Address)
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return TrimRecipientList(string.Join(", ", list));
    }

    /// <summary>
    /// Gmail: a raw To/Cc header, which may carry display names
    /// ("Colin Martin &lt;colin@x.com&gt;, b@y.com"). Kept as addresses only so
    /// every provider stores the same shape.
    /// </summary>
    private static string? FormatHeaderAddressList(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
            return null;

        var list = headerValue
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(part =>
            {
                part = part.Trim();

                var open = part.LastIndexOf('<');
                var close = part.LastIndexOf('>');

                if (open >= 0 && close > open)
                    part = part.Substring(open + 1, close - open - 1);

                return part.Trim().Trim('"').Trim();
            })
            .Where(address => address.Contains('@'))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return TrimRecipientList(string.Join(", ", list));
    }

    /// <summary>
    /// Graph: a toRecipients / ccRecipients array of
    /// <c>{ emailAddress: { address } }</c>.
    /// </summary>
    private static string? FormatGraphRecipients(object? node)
    {
        if (node is not Newtonsoft.Json.Linq.JArray array || array.Count == 0)
            return null;

        var list = array
            .Select(entry => JsonStr(entry, "emailAddress", "address"))
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return TrimRecipientList(string.Join(", ", list));
    }

    private static bool DetectAutoReply(string? subject, string? body, string? rawHeaders)
    {
        var headers = rawHeaders ?? string.Empty;

        // Auto-Submitted is the standard and strongest signal. "no" explicitly
        // means that the message was not generated automatically.
        if (Regex.IsMatch(
                headers,
                @"(?im)^\s*Auto-Submitted\s*:\s*(?!no(?:\s|;|$))\S+"))
        {
            Console.WriteLine(
                $"🤖 Auto reply detected: Auto-Submitted header. Subject: {subject ?? "(no subject)"}");
            return true;
        }

        if (Regex.IsMatch(
                headers,
                @"(?im)^\s*X-(?:AutoReply|Autorespond)\s*:\s*(?!no(?:\s|;|$))\S+"))
        {
            Console.WriteLine(
                $"🤖 Auto reply detected: X-AutoReply/X-Autorespond header. Subject: {subject ?? "(no subject)"}");
            return true;
        }

        var subjectText = subject ?? string.Empty;
        if (Regex.IsMatch(
                subjectText,
                @"^\s*(?:(?:re|fw|fwd)\s*:\s*)*(?:automatic\s+reply|auto(?:matic)?[- ]?response|auto[- ]?reply|out\s+of\s+(?:the\s+)?office|ooo\b|away\s+from\s+(?:the\s+)?office|vacation\s+(?:reply|response))",
                RegexOptions.IgnoreCase))
        {
            Console.WriteLine(
                $"🤖 Auto reply detected: subject pattern matched. Subject: {subjectText}");
            return true;
        }

        var bodyText = System.Net.WebUtility.HtmlDecode(
            Regex.Replace(body ?? string.Empty, @"<[^>]+>", " "));

        var matchedBodyPattern = Regex.IsMatch(
            bodyText,
            @"\b(?:this\s+is\s+an\s+automated\s+(?:reply|response)|i\s+am\s+(?:currently\s+)?out\s+of\s+(?:the\s+)?office|i(?:'|’)m\s+(?:currently\s+)?out\s+of\s+(?:the\s+)?office|i\s+will\s+be\s+away\s+until|i\s+am\s+(?:currently\s+)?unavailable\s+and\s+will\s+return)\b",
            RegexOptions.IgnoreCase);

        if (matchedBodyPattern)
        {
            Console.WriteLine(
                $"🤖 Auto reply detected: body pattern matched. Subject: {subject ?? "(no subject)"}");
        }

        return matchedBodyPattern;
    }

    public async Task SyncEmailsAsync(Inboxcredentials setting)
    {
        Console.WriteLine($"\n🚀 Starting sync for: {setting.Username}");

        using var client = new ImapClient();

        var option = _inboxRepository.GetSecureOption(setting.encryption);

        await client.ConnectAsync(
            setting.Host,
            setting.Port,
            option);

        Console.WriteLine("🔌 Connected to IMAP");

        await client.AuthenticateAsync(
            setting.Username,
            setting.Password);

        Console.WriteLine("🔐 Authenticated");

        var inbox = client.Inbox;

        await inbox.OpenAsync(FolderAccess.ReadOnly);

        Console.WriteLine("📂 Inbox opened");

        var sinceDate = DateTime.UtcNow.AddHours(-24);

        var uids = await inbox.SearchAsync(
            SearchQuery.DeliveredAfter(sinceDate)
        );

        Console.WriteLine($"📊 Total UIDs: {uids.Count}");
        Console.WriteLine($"📌 LastUid: {setting.LastUid}");

        var newUids = uids
            .Where(uid => uid.Id > setting.LastUid)
            .OrderBy(uid => uid.Id)
            .ToList();

        Console.WriteLine($"📩 New Emails: {newUids.Count}");

        long maxUid = setting.LastUid;

        foreach (var uid in newUids)
        {
            try
            {
                Console.WriteLine($"\n📨 Processing UID: {uid.Id}");

                var msg = await inbox.GetMessageAsync(uid);

                Console.WriteLine($"📧 Subject: {msg.Subject}");

                // =========================================
                // PROVIDER DETECTION
                // =========================================

                string provider = "Unknown";

                var dkim = msg.Headers["DKIM-Signature"];

                if (!string.IsNullOrEmpty(dkim))
                {
                    if (dkim.Contains("google.com"))
                        provider = "Gmail";
                    else if (dkim.Contains("outlook.com") || dkim.Contains("microsoft.com"))
                        provider = "Outlook";
                }

                if (provider == "Unknown")
                {
                    var receivedHeaders = msg.Headers
                        .Where(h => h.Field == "Received");

                    foreach (var h in receivedHeaders)
                    {
                        var val = h.Value.ToLower();

                        if (val.Contains("google.com"))
                        {
                            provider = "Gmail";
                            break;
                        }

                        if (val.Contains("outlook.com") ||
                            val.Contains("microsoft.com"))
                        {
                            provider = "Outlook";
                            break;
                        }
                    }
                }

                if (provider == "Unknown")
                {
                    var mailer =
                        msg.Headers["X-Mailer"] ??
                        msg.Headers["User-Agent"];

                    if (!string.IsNullOrEmpty(mailer))
                    {
                        if (mailer.Contains("Outlook"))
                            provider = "Outlook";
                        else if (mailer.Contains("Apple Mail"))
                            provider = "Apple";
                        else if (mailer.Contains("Gmail"))
                            provider = "Gmail";
                    }
                }

                Console.WriteLine($"📡 Provider: {provider}");

                // =========================================
                // BODY
                // =========================================

                string rawBody = msg.HtmlBody ?? msg.TextBody ?? "";

                var trackingId =
                    EmailTrackingHelper.ExtractinboxTrackingId(rawBody);

                var bounceInfo = BounceParser.Parse(new BounceMailInput
                {
                    FromEmail = msg.From.Mailboxes.FirstOrDefault()?.Address,
                    Subject = msg.Subject,
                    Body = rawBody,
                    HeadersText = msg.Headers.ToString(),
                    Provider = provider
                });
                Console.WriteLine($"🎯 TrackingId: {trackingId}");

                Console.WriteLine($"RAW BODY LENGTH = {rawBody?.Length}");

                var body = ExtractOnlyReply(rawBody);

                Console.WriteLine($"EXTRACTED BODY LENGTH = {body?.Length}");
                //body ??= "";

                //if (body.Length > 4000)
                //    body = body.Substring(0, 4000);

                // =========================================
                // HEADERS
                // =========================================

                var normalizedMessageId =
                    NormalizeMessageId(msg.MessageId);

                normalizedMessageId =
                    string.IsNullOrWhiteSpace(normalizedMessageId)
                    ? Guid.NewGuid().ToString()
                    : normalizedMessageId;

                var normalizedInReplyTo =
                    NormalizeMessageId(msg.Headers["In-Reply-To"]);

                var rawReferences = msg.Headers["References"];

                var threadIndex = msg.Headers["Thread-Index"];

                if (!string.IsNullOrWhiteSpace(threadIndex))
                {
                    threadIndex = threadIndex.Substring(
                        0,
                        Math.Min(threadIndex.Length, 255));
                }

                Console.WriteLine($"🧵 THREAD-INDEX: {threadIndex}");
                Console.WriteLine("=================================");
                Console.WriteLine($"📨 MESSAGE-ID: {normalizedMessageId}");
                Console.WriteLine($"↩️ IN-REPLY-TO: {normalizedInReplyTo}");
                Console.WriteLine($"📚 REFERENCES: {rawReferences}");
                Console.WriteLine("=================================");

                // =========================================
                // BOUNCE MAIL SAVE
                // =========================================

                var referenceIds = new List<string>();

                if (!string.IsNullOrWhiteSpace(rawReferences))
                {
                    referenceIds = rawReferences
                        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Select(NormalizeMessageId)
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Distinct()
                        .ToList();
                }

                bool bounceSaved = await SaveBounceIfNeededAsync(new BounceSaveInput
                {
                    ClientId = setting.ClientId,
                    InboxId = setting.Id,
                    TrackingId = trackingId,
                    BounceInfo = bounceInfo,

                    BounceMessageId = normalizedMessageId,
                    AlternateBounceMessageId = null,

                    InReplyTo = normalizedInReplyTo,
                    ReferenceIds = referenceIds,

                    Provider = "SMTP",
                    BounceDate = msg.Date.UtcDateTime,

                    RawHeaders = msg.Headers.ToString(),
                    RawBody = rawBody
                });

                if (bounceSaved)
                {
                    if (uid.Id > maxUid)
                        maxUid = uid.Id;

                    if (maxUid > setting.LastUid)
                    {
                        setting.LastUid = maxUid;
                        _context.Inboxcredentials.Update(setting);
                        await _context.SaveChangesAsync();
                    }

                    continue;
                }

                var isAutoReply = DetectAutoReply(
                    msg.Subject,
                    rawBody,
                    msg.Headers.ToString());

                var fromEmail =
                    msg.From.Mailboxes.FirstOrDefault()?.Address;

                var fromName =
                    msg.From.Mailboxes.FirstOrDefault()?.Name;

                // =========================================
                // SKIP OWN MAILS
                // =========================================

                if (!string.IsNullOrWhiteSpace(fromEmail) &&
                    fromEmail.Equals(
                        setting.EmailAddress,
                        StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("⚠️ Own mail skipped");
                    continue;
                }

                bool isOurSender = await _context.EmailLogs
                    .AnyAsync(x =>
                        x.SenderEmailId == fromEmail &&
                        x.ClientId == setting.ClientId &&
                        x.outboxid == setting.Outboxid);

                if (isOurSender)
                {
                    Console.WriteLine("⚠️ Our sender mail skipped");
                    continue;
                }

                bool isOurReply = await _context.EmailLogs
                    .AnyAsync(x =>
                        x.MessageId == normalizedMessageId);

                if (isOurReply)
                {
                    Console.WriteLine("⚠️ Our ThreadReply skipped");
                    continue;
                }

                // =========================================
                // FIND THREAD
                // =========================================

                EmailLog? sent = null;

                if (trackingId != null)
                {
                    sent = await _context.EmailLogs
                        .FirstOrDefaultAsync(x =>
                            x.TrackingId == trackingId);

                    if (sent != null)
                        Console.WriteLine("🔥 Matched via TrackingId");
                }

                if (sent == null &&
                    !string.IsNullOrWhiteSpace(normalizedInReplyTo))
                {
                    sent = await _context.EmailLogs
                        .FirstOrDefaultAsync(x =>
                            x.MessageId == normalizedInReplyTo);

                    if (sent != null)
                        Console.WriteLine("✅ Matched via InReplyTo");
                }

                if (sent == null &&
                    !string.IsNullOrWhiteSpace(rawReferences))
                {
                    var refs = rawReferences
                        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Select(NormalizeMessageId)
                        .Distinct()
                        .ToList();

                    foreach (var refId in refs)
                    {
                        sent = await _context.EmailLogs
                            .FirstOrDefaultAsync(x =>
                                x.MessageId == refId);

                        if (sent != null)
                        {
                            Console.WriteLine("✅ Matched via References");
                            break;
                        }
                    }
                }
                
                // =========================================
                // SAVE REPLY
                // =========================================

                if (sent != null)
                {
                    bool alreadyExists = await _context.EmailReplies
                        .AnyAsync(x =>
                            x.MessageId == normalizedMessageId);

                    if (alreadyExists)
                    {
                        Console.WriteLine("⚠️ Duplicate MessageId skipped");
                        continue;
                    }

                    var replyEntity = new EmailReplies
                    {
                        ClientId = sent.ClientId,

                        ContactId = sent.ContactId,

                        CampaignId = sent.CampaignId,

                        MessageId = normalizedMessageId,

                        InReplyTo = normalizedInReplyTo,

                        FromEmail = msg.From.ToString(),

                        FromName = fromName,

                        ToEmail = setting.EmailAddress,

                        ToRecipients = FormatAddressList(msg.To),

                        CcEmail = FormatAddressList(msg.Cc),

                        Inboxid = setting.Id,

                        Subject = (msg.Subject ?? "")
                            .Substring(0,
                                Math.Min(
                                    (msg.Subject ?? "").Length,
                                    500)),

                        Body = body,
                        IsAutoReply = isAutoReply,
                        Provider = "SMTP",
                        TrackingId = trackingId ?? sent.TrackingId,

                        Date = msg.Date.UtcDateTime,

                        ThreadId = !string.IsNullOrWhiteSpace(threadIndex)
                            ? threadIndex
                            : (sent.ThreadId ?? sent.MessageId)
                    };

                    _context.EmailReplies.Add(replyEntity);

                    await _context.SaveChangesAsync();

                    // =========================================
                    // SAVE ATTACHMENTS
                    // =========================================

                    if (msg.Attachments != null && msg.Attachments.Any())
                    {
                        var uploadPath = Path.Combine(
                            Directory.GetCurrentDirectory(),
                            "wwwroot",
                            "email-attachments");

                        if (!Directory.Exists(uploadPath))
                            Directory.CreateDirectory(uploadPath);

                        foreach (var attachment in msg.Attachments)
                        {
                            try
                            {
                                if (attachment is MimePart part)
                                {
                                    var originalFileName =
                                        string.IsNullOrWhiteSpace(part.FileName)
                                        ? "file"
                                        : part.FileName;

                                    var uniqueFileName =
                                        $"{Guid.NewGuid()}_{originalFileName}";

                                    var fullPath =
                                        Path.Combine(uploadPath, uniqueFileName);

                                    using (var stream = File.Create(fullPath))
                                    {
                                        await part.Content.DecodeToAsync(stream);
                                    }

                                    long? fileSize = null;

                                    if (File.Exists(fullPath))
                                    {
                                        fileSize =
                                            new FileInfo(fullPath).Length;
                                    }

                                    _context.EmailAttachments.Add(
                                        new EmailAttachment
                                        {
                                            MessageId = normalizedMessageId,

                                            FileName = uniqueFileName,

                                            OriginalFileName = originalFileName,

                                            ContentType =
                                                part.ContentType?.MimeType,

                                            FilePath =
                                                $"/email-attachments/{uniqueFileName}",

                                            FileSize = fileSize,

                                            Provider = "SMTP",

                                            CreatedAt = DateTime.UtcNow
                                        });
                                }
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine("❌ Attachment Save Error");
                                Console.WriteLine(ex.Message);
                            }
                        }

                        await _context.SaveChangesAsync();

                        Console.WriteLine("📎 Reply Attachments Saved");
                    }

                    Console.WriteLine("💾 PK Reply Saved");
                }

                // =========================================
                // NORMAL MAIL
                // =========================================

                else
                {
                    var existingContact = await (
                        from c in _context.contacts
                        join d in _context.data_files
                            on c.DataFileId equals d.id
                        where c.email == fromEmail
                              && d.client_id == setting.ClientId
                        select c
                    ).FirstOrDefaultAsync();

                    // =========================================
                    // EXISTING CONTACT
                    // =========================================

                    if (existingContact != null)
                    {
                        bool alreadyReplyExists =
                            await _context.EmailReplies
                                .AnyAsync(x =>
                                    x.MessageId == normalizedMessageId);

                        if (alreadyReplyExists)
                        {
                            Console.WriteLine("⚠️ Duplicate MessageId skipped");
                            continue;
                        }

                        _context.EmailReplies.Add(new EmailReplies
                        {
                            ClientId = setting.ClientId,

                            ContactId = existingContact.id,

                            MessageId = normalizedMessageId,

                            InReplyTo = normalizedInReplyTo,

                            FromEmail = fromEmail,

                            FromName = fromName,
                            Provider = "SMTP",

                            ToEmail = setting.EmailAddress,

                            ToRecipients = FormatAddressList(msg.To),

                            CcEmail = FormatAddressList(msg.Cc),

                            Subject = (msg.Subject ?? "")
                                .Substring(0,
                                    Math.Min(
                                        (msg.Subject ?? "").Length,
                                        500)),

                            Inboxid = setting.Id,

                            Body = body,
                            IsAutoReply = isAutoReply,

                            TrackingId = Guid.NewGuid(),

                            Date = msg.Date.UtcDateTime,

                            ThreadId = !string.IsNullOrWhiteSpace(threadIndex)
                                ? threadIndex
                                : normalizedMessageId
                        });

                        Console.WriteLine("💾 Existing Contact Mail Saved In Replies");
                    }

                    // =========================================
                    // NEW CONTACT
                    // =========================================

                    else
                    {
                        trackingId = Guid.NewGuid();

                        var contactResult =
                            await _contact.SaveConversationContactAsync(
                                fromName,
                                fromEmail,
                                setting.ClientId);

                        if (!contactResult.Success)
                        {
                            Console.WriteLine(contactResult.Message);
                        }

                        bool alreadyExists =
                            await _context.InboxEmails
                                .AnyAsync(x =>
                                    x.MessageId == normalizedMessageId);

                        if (alreadyExists)
                        {
                            Console.WriteLine("⚠️ Duplicate MessageId skipped");
                            continue;
                        }

                        var inboxEntity = new InboxEmails
                        {
                            InboxId = setting.Id,

                            ClientId = setting.ClientId,

                            MessageId = normalizedMessageId,

                            InReplyTo = normalizedInReplyTo,

                            FromEmail = fromEmail,

                            FromName = fromName,

                            ToEmail = setting.EmailAddress,

                            ToRecipients = FormatAddressList(msg.To),

                            CcEmail = FormatAddressList(msg.Cc),

                            Subject = (msg.Subject ?? "")
                                .Substring(0,
                                    Math.Min(
                                        (msg.Subject ?? "").Length,
                                        500)),

                            Contactid = contactResult.ContactId,

                            Body = body,
                            IsAutoReply = isAutoReply,

                            Date = msg.Date.UtcDateTime,

                            IsRead = false,

                            Provider = "SMTP",

                            TrackingId = trackingId,

                            ThreadId = !string.IsNullOrWhiteSpace(threadIndex)
                                ? threadIndex
                                : normalizedMessageId
                        };

                        _context.InboxEmails.Add(inboxEntity);

                        await _context.SaveChangesAsync();

                        // =========================================
                        // SAVE INBOX ATTACHMENTS
                        // =========================================

                        if (msg.Attachments != null && msg.Attachments.Any())
                        {
                            var uploadPath = Path.Combine(
                                Directory.GetCurrentDirectory(),
                                "wwwroot",
                                "email-attachments");

                            if (!Directory.Exists(uploadPath))
                                Directory.CreateDirectory(uploadPath);

                            foreach (var attachment in msg.Attachments)
                            {
                                try
                                {
                                    if (attachment is MimePart part)
                                    {
                                        var originalFileName =
                                            string.IsNullOrWhiteSpace(part.FileName)
                                            ? "file"
                                            : part.FileName;

                                        var uniqueFileName =
                                            $"{Guid.NewGuid()}_{originalFileName}";

                                        var fullPath =
                                            Path.Combine(uploadPath, uniqueFileName);

                                        using (var stream = File.Create(fullPath))
                                        {
                                            await part.Content.DecodeToAsync(stream);
                                        }

                                        long? fileSize = null;

                                        if (File.Exists(fullPath))
                                        {
                                            fileSize =
                                                new FileInfo(fullPath).Length;
                                        }

                                        _context.EmailAttachments.Add(
                                            new EmailAttachment
                                            {
                                                MessageId = normalizedMessageId,

                                                FileName = uniqueFileName,

                                                OriginalFileName = originalFileName,

                                                ContentType =
                                                    part.ContentType?.MimeType,

                                                FilePath =
                                                    $"/email-attachments/{uniqueFileName}",

                                                FileSize = fileSize,

                                                Provider = "SMTP",

                                                CreatedAt = DateTime.UtcNow
                                            });
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Console.WriteLine("❌ Inbox Attachment Save Error");
                                    Console.WriteLine(ex.Message);
                                }
                            }

                            await _context.SaveChangesAsync();

                            Console.WriteLine("📎 Inbox Attachments Saved");
                        }

                        Console.WriteLine("📥 Normal Inbox Mail Saved");
                    }
                }

                // =========================================
                // UPDATE UID
                // =========================================

                if (uid.Id > maxUid)
                    maxUid = uid.Id;

                if (maxUid > setting.LastUid)
                {
                    setting.LastUid = maxUid;

                    _context.Inboxcredentials.Update(setting);

                    Console.WriteLine($"📌 LastUid Updated → {maxUid}");
                }

                await _context.SaveChangesAsync();

                Console.WriteLine("✅ DB Saved");
            }
            catch (Exception ex)
            {
                Console.WriteLine("❌ ERROR");
                Console.WriteLine(ex.Message);

                if (ex.InnerException != null)
                {
                    Console.WriteLine("💥 INNER ERROR");
                    Console.WriteLine(ex.InnerException.Message);
                }
            }
        }

        await client.DisconnectAsync(true);

        Console.WriteLine($"🔌 Disconnected: {setting.Username}");
    }
    public async Task SyncGmailInboxAsync(EmailOAuthTokens tokenData)
    {
        Console.WriteLine($"🚀 Gmail Sync Start: {tokenData.Email}");

        tokenData = await _emailSending.GetValidGmailTokenAsync(tokenData.Id);

        if (tokenData == null)
        {
            Console.WriteLine("❌ Token invalid");
            return;
        }

        var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", tokenData.AccessToken);

        var lastSync = tokenData.LastInboxSyncAt ?? DateTime.UtcNow.AddDays(-1);
        lastSync = lastSync.AddMinutes(-2);

        var unixTime = ((DateTimeOffset)lastSync).ToUnixTimeSeconds();

        string nextPageToken = null;
        int processed = 0;
        int limit = 100;

        DateTime? latestEmailTime = null;

        do
        {
            var url =
                $"https://gmail.googleapis.com/gmail/v1/users/me/messages?q=after:{unixTime} in:inbox&maxResults=50";

            if (!string.IsNullOrEmpty(nextPageToken))
                url += $"&pageToken={nextPageToken}";

            var res = await http.GetAsync(url);
            var json = await res.Content.ReadAsStringAsync();

            if (!res.IsSuccessStatusCode)
            {
                Console.WriteLine($"❌ Gmail List API failed: {json}");
                return;
            }

            dynamic listObj =
                Newtonsoft.Json.JsonConvert.DeserializeObject(json);

            if (listObj.messages == null)
            {
                Console.WriteLine("📭 No messages");
                break;
            }

            foreach (var m in listObj.messages)
            {
                try
                {
                    string gmailMessageId = m.id;

                    var msgRes = await http.GetAsync(
                        $"https://gmail.googleapis.com/gmail/v1/users/me/messages/{gmailMessageId}?format=full");

                    var msgJson = await msgRes.Content.ReadAsStringAsync();

                    if (!msgRes.IsSuccessStatusCode)
                    {
                        Console.WriteLine($"❌ Gmail Message API failed: {msgJson}");
                        continue;
                    }

                    dynamic msg =
                        Newtonsoft.Json.JsonConvert.DeserializeObject(msgJson);

                    var headers = msg.payload.headers;

                    string rawHeadersText = "";

                    foreach (var h in headers)
                    {
                        string headerName = h.name != null ? h.name.ToString() : "";
                        string headerValue = h.value != null ? h.value.ToString() : "";

                        rawHeadersText += $"{headerName}: {headerValue}\n";
                    }

                    string messageId =
                        NormalizeMessageId(GetHeader(headers, "Message-ID"));

                    if (string.IsNullOrWhiteSpace(messageId))
                        messageId = gmailMessageId;

                    bool replyExists = await _context.EmailReplies
                        .AnyAsync(x =>
                            x.MessageId == messageId ||
                            x.MessageId == gmailMessageId);

                    if (replyExists)
                        continue;

                    bool inboxExistsAlready = await _context.InboxEmails
                        .AnyAsync(x =>
                            x.MessageId == messageId ||
                            x.MessageId == gmailMessageId);

                    if (inboxExistsAlready)
                        continue;

                    string gmailThreadId = msg.threadId?.ToString() ?? "";

                    string subject = GetHeader(headers, "Subject");
                    string fromHeader = GetHeader(headers, "From");

                    // Everyone the message was addressed to, for the Cc line
                    // in the reader and for Reply all.
                    string toRecipients =
                        FormatHeaderAddressList(GetHeader(headers, "To"));
                    string ccRecipients =
                        FormatHeaderAddressList(GetHeader(headers, "Cc"));

                    string fromName = "";
                    string fromAddress = fromHeader;

                    if (!string.IsNullOrWhiteSpace(fromHeader) &&
                        fromHeader.Contains("<"))
                    {
                        fromName =
                            fromHeader.Split('<')[0].Trim().Trim('"');

                        fromAddress = fromHeader.Substring(
                            fromHeader.IndexOf('<') + 1
                        ).TrimEnd('>');
                    }

                    string inReplyTo =
                        NormalizeMessageId(GetHeader(headers, "In-Reply-To"));

                    string references = GetHeader(headers, "References");

                    var referenceIds = (references ?? "")
                        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Select(NormalizeMessageId)
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Distinct()
                        .ToList();

                    if (!string.IsNullOrWhiteSpace(fromAddress) &&
                        fromAddress.Equals(
                            tokenData.Email,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine("Own mail skipped");
                        continue;
                    }

                    bool isOurReply = await _context.EmailLogs
                        .AnyAsync(x =>
                            x.MessageId == messageId ||
                            x.MessageId == gmailMessageId);

                    if (isOurReply)
                    {
                        Console.WriteLine("⚠️ Our ThreadReply skipped");
                        continue;
                    }

                    bool isOurSenderGmail = await _context.EmailLogs
                        .AnyAsync(x =>
                            x.SenderEmailId == fromAddress &&
                            x.ClientId == tokenData.ClientId &&
                            x.outboxid == tokenData.Id);

                    if (isOurSenderGmail)
                    {
                        Console.WriteLine("Our sender mail skipped");
                        continue;
                    }

                    string body = ExtractBody(msg.payload);

                    var bounceInfo = BounceParser.Parse(new BounceMailInput
                    {
                        FromEmail = fromAddress,
                        Subject = subject,
                        Body = body,
                        HeadersText = rawHeadersText,
                        Provider = "Gmail"
                    });

                    var cleanbody = Regex.Replace(
                        body,
                        @"TRACKING_ID:[0-9a-fA-F\-]{36}",
                        "");

                    //cleanbody = Regex.Replace(
                    //    cleanbody,
                    //    @"(?m)^>\s?",
                    //    "");

                    cleanbody = cleanbody.Trim();
                    cleanbody = ExtractOnlyReply(cleanbody);
                    cleanbody ??= "";

                    //if (cleanbody.Length > 4000)
                    //    cleanbody = cleanbody.Substring(0, 4000);

                    DateTime emailDate = DateTime.UtcNow;

                    if (msg.internalDate != null)
                    {
                        long internalDate = (long)msg.internalDate;
                        emailDate =
                            DateTimeOffset
                            .FromUnixTimeMilliseconds(internalDate)
                            .UtcDateTime;
                    }

                    EmailLog sentMail = null;

                    var trackingId =
                        EmailTrackingHelper.ExtractinboxTrackingId(body);
                    bool bounceSaved = await SaveBounceIfNeededAsync(new BounceSaveInput
                    {
                        ClientId = tokenData.ClientId,
                        InboxId = tokenData.Id,
                        TrackingId = trackingId,
                        BounceInfo = bounceInfo,

                        BounceMessageId = messageId,
                        AlternateBounceMessageId = gmailMessageId,

                        InReplyTo = inReplyTo,
                        ReferenceIds = referenceIds,

                        Provider = "Gmail",
                        BounceDate = emailDate,

                        RawHeaders = rawHeadersText,
                        RawBody = body
                    });

                    if (bounceSaved)
                    {
                        if (latestEmailTime == null || emailDate > latestEmailTime)
                        {
                            latestEmailTime = emailDate;
                        }

                        processed++;

                        continue;
                    }

                    var isAutoReply = DetectAutoReply(
                        subject,
                        body,
                        rawHeadersText);

                    if (replyExists || inboxExistsAlready)
                    {
                        Console.WriteLine("⚠️ Duplicate Gmail mail skipped");
                        continue;
                    }

                    if (trackingId != null)
                    {
                        sentMail = await _context.EmailLogs
                            .FirstOrDefaultAsync(x =>
                                x.TrackingId == trackingId);

                        if (sentMail != null)
                            Console.WriteLine("🔥 Matched via TrackingId");
                    }

                    if (sentMail == null &&
                        !string.IsNullOrWhiteSpace(inReplyTo))
                    {
                        sentMail = await _context.EmailLogs
                            .FirstOrDefaultAsync(x =>
                                x.MessageId == inReplyTo);

                        if (sentMail != null)
                            Console.WriteLine("✅ Matched via InReplyTo");
                    }

                    if (sentMail == null && referenceIds.Any())
                    {
                        foreach (var refId in referenceIds)
                        {
                            sentMail = await _context.EmailLogs
                                .FirstOrDefaultAsync(x =>
                                    x.MessageId == refId);

                            if (sentMail != null)
                            {
                                Console.WriteLine("✅ Matched via References");
                                break;
                            }
                        }
                    }

                    EmailReplies? savedReply = null;
                    InboxEmails? savedInbox = null;

                    if (sentMail != null)
                    {
                        savedReply = new EmailReplies
                        {
                            ClientId = sentMail.ClientId,
                            ContactId = sentMail.ContactId,
                            CampaignId = sentMail.CampaignId,

                            MessageId = messageId,
                            InReplyTo = inReplyTo,
                            FromEmail = fromAddress,
                            FromName = fromName,
                            ToEmail = tokenData.Email,

                            ToRecipients = toRecipients,

                            CcEmail = ccRecipients,

                            Subject = subject,
                            Inboxid = tokenData.Id,
                            Body = cleanbody,
                            IsAutoReply = isAutoReply,
                            TrackingId = trackingId ?? sentMail.TrackingId,
                            Date = emailDate,
                            Provider = "Gmail",
                            ThreadId = !string.IsNullOrWhiteSpace(gmailThreadId)
                                ? gmailThreadId
                                : (sentMail.ThreadId ?? sentMail.MessageId)
                        };

                        _context.EmailReplies.Add(savedReply);

                        Console.WriteLine($"💾 Gmail Reply Saved: {subject}");
                    }
                    else
                    {
                        if (!tokenData.FullInboxSync)
                        {
                            Console.WriteLine("❌ Not our email → Skipped");
                            continue;
                        }

                        var existingContact = await _context.contacts
                            .Join(
                                _context.data_files,
                                c => c.DataFileId,
                                d => d.id,
                                (c, d) => new { c, d }
                            )
                            .Where(x =>
                                x.c.email == fromAddress &&
                                x.d.client_id == tokenData.ClientId)
                            .Select(x => x.c)
                            .FirstOrDefaultAsync();

                        var inboxExists = await _context.InboxEmails
                            .FirstOrDefaultAsync(x =>
                                x.FromEmail == fromAddress);

                        bool isReplyToInboxThread =
                            inboxExists != null &&
                            (
                                inboxExists.MessageId == inReplyTo ||
                                referenceIds.Contains(inboxExists.MessageId)
                            );

                        if (isReplyToInboxThread)
                        {
                            savedReply = new EmailReplies
                            {
                                ClientId = tokenData.ClientId,
                                ContactId = inboxExists.Contactid,

                                MessageId = messageId,
                                InReplyTo = inReplyTo,
                                FromEmail = fromAddress,
                                FromName = fromName,
                                ToEmail = tokenData.Email,

                                ToRecipients = toRecipients,

                                CcEmail = ccRecipients,
                                Subject = subject,
                                Inboxid = tokenData.Id,
                                Body = cleanbody,
                                IsAutoReply = isAutoReply,
                                TrackingId = inboxExists.TrackingId,
                                Date = emailDate,
                                Provider = "Gmail",
                                ThreadId = !string.IsNullOrWhiteSpace(gmailThreadId)
                                    ? gmailThreadId
                                    : (inboxExists.ThreadId ??
                                       inboxExists.MessageId)
                            };

                            _context.EmailReplies.Add(savedReply);

                            Console.WriteLine("💾 Gmail Inbox Thread Reply Saved");
                        }
                        else if (existingContact != null)
                        {
                            savedReply = new EmailReplies
                            {
                                ClientId = tokenData.ClientId,
                                ContactId = existingContact.id,

                                MessageId = messageId,
                                InReplyTo = inReplyTo,
                                FromEmail = fromAddress,
                                FromName = fromName,
                                ToEmail = tokenData.Email,

                                ToRecipients = toRecipients,

                                CcEmail = ccRecipients,
                                Subject = subject,
                                Inboxid = tokenData.Id,
                                Body = cleanbody,
                                IsAutoReply = isAutoReply,
                                TrackingId = Guid.NewGuid(),
                                Date = emailDate,
                                Provider = "Gmail",
                                ThreadId = !string.IsNullOrWhiteSpace(gmailThreadId)
                                    ? gmailThreadId
                                    : messageId
                            };

                            _context.EmailReplies.Add(savedReply);

                            Console.WriteLine(
                                "💾 Gmail Existing Contact Mail Saved In Replies");
                        }
                        else
                        {
                            trackingId = Guid.NewGuid();

                            var contactResult =
                                await _contact.SaveConversationContactAsync(
                                    fromName,
                                    fromAddress,
                                    tokenData.ClientId);

                            if (!contactResult.Success)
                            {
                                Console.WriteLine(contactResult.Message);
                            }

                            savedInbox = new InboxEmails
                            {
                                InboxId = tokenData.Id,
                                ClientId = tokenData.ClientId,

                                MessageId = messageId,
                                InReplyTo = inReplyTo,
                                FromEmail = fromAddress,
                                FromName = fromName,
                                ToEmail = tokenData.Email,

                                ToRecipients = toRecipients,

                                CcEmail = ccRecipients,
                                Subject = subject,
                                Contactid = contactResult.ContactId,
                                Body = cleanbody,
                                IsAutoReply = isAutoReply,
                                Date = emailDate,
                                IsRead = false,
                                Provider = "Gmail",
                                TrackingId = trackingId,

                                ThreadId = !string.IsNullOrWhiteSpace(gmailThreadId)
                                    ? gmailThreadId
                                    : messageId
                            };

                            _context.InboxEmails.Add(savedInbox);

                            Console.WriteLine("📥 Gmail Normal Inbox Mail Saved");
                        }
                    }

                    await _context.SaveChangesAsync();

                    await SaveGmailAttachmentsAsync(
                        http,
                        gmailMessageId,
                        messageId,
                        msg.payload);

                    if (latestEmailTime == null ||
                        emailDate > latestEmailTime)
                    {
                        latestEmailTime = emailDate;
                    }

                    processed++;

                    if (processed >= limit)
                        break;
                }
                catch (Exception ex)
                {
                    Console.WriteLine("❌ Gmail ERROR");
                    Console.WriteLine(ex.Message);

                    if (ex.InnerException != null)
                    {
                        Console.WriteLine("💥 INNER ERROR");
                        Console.WriteLine(ex.InnerException.Message);
                    }
                }
            }

            if (processed >= limit)
                break;

            nextPageToken = listObj.nextPageToken;

        } while (!string.IsNullOrEmpty(nextPageToken));

        if (latestEmailTime != null)
        {
            tokenData.LastInboxSyncAt =
                latestEmailTime.Value.AddSeconds(-5);
        }

        await _context.SaveChangesAsync();

        Console.WriteLine($"✅ Gmail Sync Done: {processed} mails processed");
    }
    public async Task SyncOutlookInboxAsync(EmailOAuthTokens tokenData)
    {
        Console.WriteLine($"🚀 Outlook Sync Start: {tokenData.Email}");

        // 🔥 Token refresh
        tokenData = await _emailSending.GetValidOutlookTokenAsync(tokenData.Id);

        if (tokenData == null)
        {
            Console.WriteLine("❌ Token invalid");
            return;
        }

        var http = new HttpClient();

        http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", tokenData.AccessToken);

        // =========================================
        // LAST SYNC
        // =========================================

        var lastSync = tokenData.LastInboxSyncAt ?? DateTime.UtcNow.AddDays(-1);

        lastSync = lastSync.AddMinutes(-2);

        string filterTime = lastSync.ToString("yyyy-MM-ddTHH:mm:ssZ");

        string url =
            $"https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages" +
            $"?$filter=receivedDateTime ge {filterTime}" +
            $"&$top=50" +
            $"&$select=id,internetMessageId,subject,from,toRecipients,ccRecipients,body,receivedDateTime,hasAttachments,internetMessageHeaders";

        string nextLink = url;

        int processed = 0;

        int limit = 100;

        DateTime? latestEmailTime = null;

        while (!string.IsNullOrEmpty(nextLink))
        {
            var res = await http.GetAsync(nextLink);

            var json = await res.Content.ReadAsStringAsync();

            if (!res.IsSuccessStatusCode)
            {
                Console.WriteLine($"❌ Outlook API failed: {json}");
                return;
            }

            dynamic data =
                Newtonsoft.Json.JsonConvert.DeserializeObject(json);

            if (data.value == null)
            {
                Console.WriteLine("📭 No messages");
                break;
            }

            foreach (var msg in data.value)
            {
                try
                {
                    string outlookMessageId = msg.id?.ToString() ?? "";

                    string messageId =
                        NormalizeMessageId(msg.internetMessageId?.ToString());

                    if (string.IsNullOrWhiteSpace(messageId))
                        messageId = outlookMessageId;

                    if (string.IsNullOrWhiteSpace(messageId))
                        continue;

                    // =========================================
                    // DUPLICATE CHECK
                    // =========================================

                    bool replyExists = await _context.EmailReplies
                         .AnyAsync(x =>
                             x.MessageId == messageId ||
                             x.MessageId == outlookMessageId);

                    bool inboxExistsAlready = await _context.InboxEmails
                        .AnyAsync(x =>
                            x.MessageId == messageId ||
                            x.MessageId == outlookMessageId);

                    string subject = JsonStr(msg, "subject");

                    if (subject.Length > 500)
                        subject = subject.Substring(0, 500);

                    string from =
                        JsonStr(msg, "from", "emailAddress", "address");

                    string fromName =
                        JsonStr(msg, "from", "emailAddress", "name");

                    // Everyone the message was addressed to, for the Cc line
                    // in the reader and for Reply all. Typed on the way out of
                    // `dynamic` so the helper call binds at compile time.
                    Newtonsoft.Json.Linq.JToken msgToken =
                        msg as Newtonsoft.Json.Linq.JToken;

                    string toRecipients =
                        FormatGraphRecipients(msgToken?["toRecipients"]);
                    string ccRecipients =
                        FormatGraphRecipients(msgToken?["ccRecipients"]);

                    // =========================================
                    // SKIP OWN MAILS
                    // =========================================

                    if (!string.IsNullOrWhiteSpace(from) &&
                        from.Equals(
                            tokenData.Email,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine("⚠️ Own mail skipped");
                        continue;
                    }

                    bool isOurSenderOutlook = await _context.EmailLogs
                        .AnyAsync(x =>
                            x.SenderEmailId == from &&
                            x.ClientId == tokenData.ClientId &&
                            x.outboxid == tokenData.Id);

                    if (isOurSenderOutlook)
                    {
                        Console.WriteLine("⚠️ Our sender mail skipped");
                        continue;
                    }

                    bool isOurReply = await _context.EmailLogs
                        .AnyAsync(x =>
                            x.MessageId == messageId ||
                            x.MessageId ==
                            $"<{messageId.Trim('<', '>')}>");

                    if (isOurReply)
                    {
                        Console.WriteLine("⚠️ Our ThreadReply skipped");
                        continue;
                    }

                    // =========================================
                    // HEADERS
                    // =========================================

                    string inReplyTo = "";
                    string threadIndex = "";
                    string references = "";
                    string rawHeadersText = "";

                    if (msg.internetMessageHeaders != null)
                    {
                        foreach (var h in msg.internetMessageHeaders)
                        {
                            string headerName = h.name?.ToString() ?? "";
                            string headerValue = h.value?.ToString() ?? "";

                            rawHeadersText += $"{headerName}: {headerValue}\n";

                            if (headerName.Equals("In-Reply-To", StringComparison.OrdinalIgnoreCase))
                            {
                                inReplyTo = NormalizeMessageId(headerValue);
                            }

                            if (headerName.Equals("References", StringComparison.OrdinalIgnoreCase))
                            {
                                references = headerValue;
                            }

                            if (headerName.Equals("Thread-Index", StringComparison.OrdinalIgnoreCase))
                            {
                                threadIndex = headerValue;
                            }
                        }
                    }

                    var referenceIds = (references ?? "")
                        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Select(NormalizeMessageId)
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Distinct()
                        .ToList();

                    if (!string.IsNullOrWhiteSpace(threadIndex))
                    {
                        threadIndex = threadIndex.Substring(
                            0,
                            Math.Min(threadIndex.Length, 255));
                    }

                    // =========================================
                    // BODY
                    // =========================================

                    string body = JsonStr(msg, "body", "content");

                    var bounceInfo = BounceParser.Parse(new BounceMailInput
                    {
                        FromEmail = from,
                        Subject = subject,
                        Body = body,
                        HeadersText = rawHeadersText,
                        Provider = "Outlook"
                    });

                    string receivedRaw = JsonStr(msg, "receivedDateTime");

                    DateTime emailDate =
                        DateTimeOffset.TryParse(receivedRaw, out var receivedAt)
                        ? receivedAt.UtcDateTime
                        : DateTime.UtcNow;

                    // =========================================
                    // CLEAN BODY
                    // =========================================

                    var cleanbody = Regex.Replace(
                        body,
                        @"TRACKING_ID:[0-9a-fA-F\-]{36}",
                        "");

                    cleanbody = Regex.Replace(
                        cleanbody,
                        @"(?m)^>\s?",
                        "");

                    cleanbody = cleanbody.Trim();

                    cleanbody = ExtractOnlyReply(cleanbody);

                    cleanbody ??= "";

                    // =========================================
                    // MATCHING LOGIC
                    // =========================================

                    EmailLog sentMail = null;

                    var trackingId =
                        EmailTrackingHelper
                        .ExtractinboxTrackingId(body);

                    bool bounceSaved = await SaveBounceIfNeededAsync(new BounceSaveInput
                    {
                        ClientId = tokenData.ClientId,
                        InboxId = tokenData.Id,
                        TrackingId = trackingId,
                        BounceInfo = bounceInfo,

                        BounceMessageId = messageId,
                        AlternateBounceMessageId = outlookMessageId,

                        InReplyTo = inReplyTo,
                        ReferenceIds = referenceIds,

                        Provider = "Outlook",
                        BounceDate = emailDate,

                        RawHeaders = rawHeadersText,
                        RawBody = body
                    });

                    if (bounceSaved)
                    {
                        if (latestEmailTime == null || emailDate > latestEmailTime)
                        {
                            latestEmailTime = emailDate;
                        }

                        processed++;

                        continue;
                    }

                    var isAutoReply = DetectAutoReply(
                        subject,
                        body,
                        rawHeadersText);

                    if (replyExists || inboxExistsAlready)
                    {
                        Console.WriteLine("⚠️ Duplicate Outlook mail skipped");
                        continue;
                    }

                    if (trackingId != null)
                    {
                        sentMail = await _context.EmailLogs
                            .FirstOrDefaultAsync(x =>
                                x.TrackingId == trackingId);

                        if (sentMail != null)
                            Console.WriteLine("🔥 Matched via TrackingId");
                    }

                    if (sentMail == null &&
                        !string.IsNullOrWhiteSpace(inReplyTo))
                    {
                        sentMail = await _context.EmailLogs
                            .FirstOrDefaultAsync(x =>
                                x.MessageId == inReplyTo);

                        if (sentMail != null)
                            Console.WriteLine("✅ Matched via InReplyTo");
                    }

                    // =========================================
                    // SAVE REPLY
                    // =========================================

                    EmailReplies? savedReply = null;

                    InboxEmails? savedInbox = null;

                    if (sentMail != null)
                    {
                        savedReply = new EmailReplies
                        {
                            ClientId = sentMail.ClientId,
                            ContactId = sentMail.ContactId,
                            CampaignId = sentMail.CampaignId,

                            MessageId = messageId,

                            InReplyTo = inReplyTo,

                            FromEmail = from,

                            ToEmail = tokenData.Email,

                            ToRecipients = toRecipients,

                            CcEmail = ccRecipients,

                            FromName = fromName,

                            Subject = subject,

                            Inboxid = tokenData.Id,

                            Body = cleanbody,
                            IsAutoReply = isAutoReply,
                            Provider = "Outlook",
                            TrackingId = sentMail.TrackingId,

                            Date = emailDate,

                            ThreadId = !string.IsNullOrWhiteSpace(threadIndex)
                                ? threadIndex
                                : (sentMail.ThreadId ?? sentMail.MessageId)
                        };

                        _context.EmailReplies.Add(savedReply);

                        Console.WriteLine($"💾 PK Reply Saved: {subject}");
                    }

                    // =========================================
                    // NORMAL MAIL
                    // =========================================

                    else
                    {
                        if (!tokenData.FullInboxSync)
                        {
                            Console.WriteLine("❌ Not our email → Skipped");
                            continue;
                        }

                        // =========================================
                        // EXISTING CONTACT CHECK
                        // =========================================

                        var existingContact = await _context.contacts
                            .Join(
                                _context.data_files,
                                c => c.DataFileId,
                                d => d.id,
                                (c, d) => new { c, d }
                            )
                            .Where(x =>
                                x.c.email == from &&
                                x.d.client_id == tokenData.ClientId)
                            .Select(x => x.c)
                            .FirstOrDefaultAsync();

                        // =========================================
                        // EXISTING INBOX THREAD
                        // =========================================

                        var inboxExists = await _context.InboxEmails
                            .FirstOrDefaultAsync(x =>
                                x.FromEmail == from);

                        // =========================================
                        // REPLY TO EXISTING INBOX THREAD
                        // =========================================

                        if (inboxExists != null &&
                            inboxExists.MessageId == inReplyTo)
                        {
                            savedReply = new EmailReplies
                            {
                                ClientId = tokenData.ClientId,

                                ContactId = inboxExists.Contactid,

                                MessageId = messageId,

                                InReplyTo = inReplyTo,

                                FromEmail = from,

                                ToEmail = tokenData.Email,

                                ToRecipients = toRecipients,

                                CcEmail = ccRecipients,

                                FromName = fromName,

                                Subject = subject,

                                Inboxid = tokenData.Id,
                                Provider = "Outlook",
                                Body = cleanbody,
                                IsAutoReply = isAutoReply,

                                TrackingId = inboxExists.TrackingId,

                                Date = emailDate,

                                ThreadId = !string.IsNullOrWhiteSpace(threadIndex)
                                    ? threadIndex
                                    : (inboxExists.ThreadId ??
                                       inboxExists.MessageId)
                            };

                            _context.EmailReplies.Add(savedReply);

                            Console.WriteLine("💾 Inbox Thread Reply Saved");
                        }

                        // =========================================
                        // EXISTING CONTACT
                        // =========================================

                        else if (existingContact != null)
                        {
                            savedReply = new EmailReplies
                            {
                                ClientId = tokenData.ClientId,

                                ContactId = existingContact.id,

                                MessageId = messageId,

                                InReplyTo = inReplyTo,

                                FromEmail = from,

                                ToEmail = tokenData.Email,

                                ToRecipients = toRecipients,

                                CcEmail = ccRecipients,

                                FromName = fromName,

                                Subject = subject,

                                Inboxid = tokenData.Id,
                                Provider = "Outlook",
                                Body = cleanbody,
                                IsAutoReply = isAutoReply,

                                TrackingId = Guid.NewGuid(),

                                Date = emailDate,

                                ThreadId = !string.IsNullOrWhiteSpace(threadIndex)
                                    ? threadIndex
                                    : messageId
                            };

                            _context.EmailReplies.Add(savedReply);

                            Console.WriteLine("💾 Existing Contact Mail Saved In Replies");
                        }

                        // =========================================
                        // NEW CONTACT
                        // =========================================

                        else
                        {
                            trackingId = Guid.NewGuid();

                            var contactResult =
                                await _contact
                                .SaveConversationContactAsync(
                                    fromName,
                                    from,
                                    tokenData.ClientId);

                            if (!contactResult.Success)
                            {
                                Console.WriteLine(contactResult.Message);
                            }

                            savedInbox = new InboxEmails
                            {
                                InboxId = tokenData.Id,

                                ClientId = tokenData.ClientId,

                                MessageId = messageId,

                                InReplyTo = inReplyTo,

                                FromEmail = from,

                                FromName = fromName,

                                ToEmail = tokenData.Email,

                                ToRecipients = toRecipients,

                                CcEmail = ccRecipients,

                                Subject = subject,

                                Contactid = contactResult.ContactId,

                                Body = cleanbody,
                                IsAutoReply = isAutoReply,

                                Date = emailDate,
                                Provider = "Outlook",
                                IsRead = false,

                                TrackingId = trackingId,

                                ThreadId = !string.IsNullOrWhiteSpace(threadIndex)
                                    ? threadIndex
                                    : messageId
                            };

                            _context.InboxEmails.Add(savedInbox);

                            Console.WriteLine("📥 Normal Inbox Mail Saved");
                        }
                    }

                    // =========================================
                    // SAVE MAIN EMAIL FIRST
                    // =========================================

                    await _context.SaveChangesAsync();

                    // =========================================
                    // ATTACHMENTS
                    // =========================================

                    bool hasAttachments =
                        msg.hasAttachments != null &&
                        msg.hasAttachments == true;

                    if (hasAttachments)
                    {
                        Console.WriteLine("📎 Fetching attachments...");

                        string graphMessageId = outlookMessageId;

                        var attachmentRes = await http.GetAsync(
                            $"https://graph.microsoft.com/v1.0/me/messages/{graphMessageId}/attachments");

                        var attachmentJson =
                            await attachmentRes.Content.ReadAsStringAsync();

                        if (attachmentRes.IsSuccessStatusCode)
                        {
                            dynamic attachmentData =
                                Newtonsoft.Json.JsonConvert
                                .DeserializeObject(attachmentJson);

                            if (attachmentData.value != null)
                            {
                                var uploadPath = Path.Combine(
                                    Directory.GetCurrentDirectory(),
                                    "wwwroot",
                                    "email-attachments");

                                if (!Directory.Exists(uploadPath))
                                    Directory.CreateDirectory(uploadPath);

                                foreach (var attachment in attachmentData.value)
                                {
                                    try
                                    {
                                        string attachmentType =
                                            attachment["@odata.type"]?.ToString();

                                        if (attachmentType != "#microsoft.graph.fileAttachment")
                                            continue;

                                        string originalFileName =
                                            attachment.name?.ToString() ?? "file";

                                        string contentType =
                                            attachment.contentType?.ToString()
                                            ?? "application/octet-stream";

                                        string base64 =
                                            attachment.contentBytes?.ToString();

                                        if (string.IsNullOrWhiteSpace(base64))
                                            continue;

                                        byte[] bytes =
                                            Convert.FromBase64String(base64);

                                        var uniqueFileName =
                                            $"{Guid.NewGuid()}_{originalFileName}";

                                        var fullPath =
                                            Path.Combine(uploadPath, uniqueFileName);

                                        await File.WriteAllBytesAsync(
                                            fullPath,
                                            bytes);

                                        long fileSize = bytes.Length;

                                        _context.EmailAttachments.Add(
                                            new EmailAttachment
                                            {
                                                MessageId = messageId,

                                                FileName = uniqueFileName,

                                                OriginalFileName = originalFileName,

                                                ContentType = contentType,

                                                FilePath =
                                                    $"/email-attachments/{uniqueFileName}",

                                                FileSize = fileSize,

                                                Provider = "Outlook",

                                                CreatedAt = DateTime.UtcNow
                                            });

                                        Console.WriteLine(
                                            $"📎 Attachment Saved: {originalFileName}");
                                    }
                                    catch (Exception ex)
                                    {
                                        Console.WriteLine(
                                            $"❌ Attachment Error: {ex.Message}");
                                    }
                                }

                                await _context.SaveChangesAsync();

                                Console.WriteLine("📎 Outlook Attachments Saved");
                            }
                        }
                        else
                        {
                            Console.WriteLine(
                                $"❌ Attachment Fetch Failed: {attachmentJson}");
                        }
                    }

                    // =========================================
                    // UPDATE SYNC TIME
                    // =========================================

                    if (latestEmailTime == null ||
                        emailDate > latestEmailTime)
                    {
                        latestEmailTime = emailDate;
                    }

                    processed++;

                    if (processed >= limit)
                        break;
                }
                catch (Exception ex)
                {
                    Console.WriteLine("❌ ERROR");
                    Console.WriteLine(ex.Message);

                    if (ex.InnerException != null)
                    {
                        Console.WriteLine("💥 INNER ERROR");
                        Console.WriteLine(ex.InnerException.Message);
                    }
                }
            }

            if (processed >= limit)
                break;

            nextLink = data["@odata.nextLink"];
        }

        // =========================================
        // UPDATE LAST SYNC
        // =========================================

        if (latestEmailTime != null)
        {
            tokenData.LastInboxSyncAt =
                latestEmailTime.Value.AddSeconds(-5);
        }

        await _context.SaveChangesAsync();

        Console.WriteLine($"✅ Outlook Sync Done: {processed} mails processed");
    }

    private async Task SaveGmailAttachmentsAsync(
        HttpClient http,
        string gmailMessageId,
        string messageId,
        dynamic payload)
    {
        if (payload == null)
            return;

        bool savedAny = false;

        var uploadPath = Path.Combine(
            Directory.GetCurrentDirectory(),
            "wwwroot",
            "email-attachments");

        if (!Directory.Exists(uploadPath))
            Directory.CreateDirectory(uploadPath);

        async Task ProcessPart(dynamic part)
        {
            if (part == null)
                return;

            if (part.parts != null)
            {
                foreach (var child in part.parts)
                {
                    await ProcessPart(child);
                }
            }

            string originalFileName = part.filename?.ToString();

            if (string.IsNullOrWhiteSpace(originalFileName))
                return;

            string contentType =
                part.mimeType?.ToString() ?? "application/octet-stream";

            string attachmentId = part.body?.attachmentId?.ToString();
            string base64 = part.body?.data?.ToString();

            if (string.IsNullOrWhiteSpace(base64) &&
                !string.IsNullOrWhiteSpace(attachmentId))
            {
                var attachmentRes = await http.GetAsync(
                    $"https://gmail.googleapis.com/gmail/v1/users/me/messages/{gmailMessageId}/attachments/{attachmentId}");

                var attachmentJson =
                    await attachmentRes.Content.ReadAsStringAsync();

                if (!attachmentRes.IsSuccessStatusCode)
                {
                    Console.WriteLine(
                        $"❌ Gmail Attachment Fetch Failed: {attachmentJson}");
                    return;
                }

                dynamic attachmentData =
                    Newtonsoft.Json.JsonConvert
                    .DeserializeObject(attachmentJson);

                base64 = attachmentData.data?.ToString();
            }

            if (string.IsNullOrWhiteSpace(base64))
                return;

            try
            {
                byte[] bytes = DecodeBase64Bytes(base64);

                var uniqueFileName =
                    $"{Guid.NewGuid()}_{originalFileName}";

                var fullPath =
                    Path.Combine(uploadPath, uniqueFileName);

                await File.WriteAllBytesAsync(fullPath, bytes);

                _context.EmailAttachments.Add(
                    new EmailAttachment
                    {
                        MessageId = messageId,
                        FileName = uniqueFileName,
                        OriginalFileName = originalFileName,
                        ContentType = contentType,
                        FilePath = $"/email-attachments/{uniqueFileName}",
                        FileSize = bytes.Length,
                        Provider = "Gmail",
                        CreatedAt = DateTime.UtcNow
                    });

                savedAny = true;

                Console.WriteLine(
                    $"📎 Gmail Attachment Saved: {originalFileName}");
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"❌ Gmail Attachment Error: {ex.Message}");
            }
        }

        await ProcessPart(payload);

        if (savedAny)
        {
            await _context.SaveChangesAsync();

            Console.WriteLine("📎 Gmail Attachments Saved");
        }
    }

    private string GetHeader(dynamic headers, string name)
    {
        foreach (var h in headers)
        {
            if (string.Equals(
                    h.name?.ToString(),
                    name,
                    StringComparison.OrdinalIgnoreCase))
            {
                return h.value;
            }
        }

        return "";
    }

    private string ExtractBody(dynamic payload)
    {
        try
        {
            if (payload == null)
                return "";

            // ✅ Direct HTML / Plain body
            if (payload.body != null && payload.body.data != null)
            {
                return DecodeBase64(payload.body.data.ToString());
            }

            if (payload.parts != null)
            {
                // ✅ First priority: HTML
                foreach (var part in payload.parts)
                {
                    var html = ExtractBodyByMimeType(part, "text/html");
                    if (!string.IsNullOrWhiteSpace(html))
                        return html;
                }

                // ✅ Second priority: Plain text
                foreach (var part in payload.parts)
                {
                    var plain = ExtractBodyByMimeType(part, "text/plain");
                    if (!string.IsNullOrWhiteSpace(plain))
                        return plain;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"❌ Body parse error: {ex.Message}");
        }

        return "";
    }

    private string ExtractBodyByMimeType(dynamic payload, string mimeType)
    {
        try
        {
            if (payload == null)
                return "";

            if (payload.mimeType != null &&
                payload.mimeType.ToString().Equals(mimeType, StringComparison.OrdinalIgnoreCase) &&
                payload.body != null &&
                payload.body.data != null)
            {
                return DecodeBase64(payload.body.data.ToString());
            }

            if (payload.parts != null)
            {
                foreach (var part in payload.parts)
                {
                    var body = ExtractBodyByMimeType(part, mimeType);
                    if (!string.IsNullOrWhiteSpace(body))
                        return body;
                }
            }
        }
        catch
        {
        }

        return "";
    }

    private string DecodeBase64(string input)
    {
        if (string.IsNullOrEmpty(input))
            return "";

        try
        {
            var bytes = DecodeBase64Bytes(input);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return "";
        }
    }

    private byte[] DecodeBase64Bytes(string input)
    {
        input = input.Replace('-', '+').Replace('_', '/');

        switch (input.Length % 4)
        {
            case 2: input += "=="; break;
            case 3: input += "="; break;
        }

        return Convert.FromBase64String(input);
    }
    //private string ExtractOnlyReply(string body)
    //{
    //    if (string.IsNullOrWhiteSpace(body))
    //        return "";

    //    // remove tracking id
    //    body = Regex.Replace(
    //        body,
    //        @"<div[^>]*>\s*TRACKING_ID:[0-9a-fA-F\-]{36}\s*</div>",
    //        "",
    //        RegexOptions.IgnoreCase);

    //    body = Regex.Replace(
    //        body,
    //        @"TRACKING_ID:[0-9a-fA-F\-]{36}",
    //        "",
    //        RegexOptions.IgnoreCase);

    //    // HTML case
    //    if (body.Contains("<"))
    //    {
    //        var quoteMatch = Regex.Match(
    //            body,
    //            @"<div[^>]*class=""[^""]*(gmail_quote|gmail_attr)[^""]*""[^>]*>|<blockquote[^>]*>|<hr[^>]*id=""replySplit[^""]*""[^>]*>",
    //            RegexOptions.IgnoreCase);

    //        if (quoteMatch.Success)
    //            body = body.Substring(0, quoteMatch.Index);

    //        body = Regex.Replace(
    //            body,
    //            @"<div[^>]*display\s*:\s*none[^>]*>.*?</div>",
    //            "",
    //            RegexOptions.IgnoreCase | RegexOptions.Singleline);

    //        body = Regex.Replace(
    //            body,
    //            @"<img[^>]*track/open[^>]*>",
    //            "",
    //            RegexOptions.IgnoreCase);

    //        return body.Trim();
    //    }

    //    // plain text case
    //    var textPatterns = new[]
    //    {
    //    @"On\s.+?wrote:",
    //    @"-----Original Message-----",
    //    @"^\s*From:\s.*$",
    //    @"^\s*Sent:\s.*$",
    //    @"^\s*To:\s.*$",
    //    @"^\s*Subject:\s.*$",
    //    @"^\s*_{5,}\s*$",
    //    @"^\s*>.*$"
    //};

    //    int cutIndex = -1;

    //    foreach (var pattern in textPatterns)
    //    {
    //        var match = Regex.Match(
    //            body,
    //            pattern,
    //            RegexOptions.IgnoreCase | RegexOptions.Multiline);

    //        if (match.Success)
    //        {
    //            if (cutIndex == -1 || match.Index < cutIndex)
    //                cutIndex = match.Index;
    //        }
    //    }

    //    if (cutIndex > 0)
    //        body = body.Substring(0, cutIndex);

    //    body = Regex.Replace(body, @"(\r?\n){3,}", "\n\n");

    //    return body.Trim();
    //}
    private string ExtractOnlyReply(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "";

        // =========================
        // remove tracking id
        // =========================
        body = Regex.Replace(
            body,
            @"<div[^>]*>\s*TRACKING_ID:[0-9a-fA-F\-]{36}\s*</div>",
            "",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        body = Regex.Replace(
            body,
            @"TRACKING_ID:[0-9a-fA-F\-]{36}",
            "",
            RegexOptions.IgnoreCase);

        // remove tracking pixel
        body = Regex.Replace(
            body,
            @"<img[^>]*track/open[^>]*>",
            "",
            RegexOptions.IgnoreCase);

        // =========================
        // HTML case
        // =========================
        if (body.Contains("<"))
        {
            //var quoteMatch = Regex.Match(
            //    body,
            //    @"<div[^>]*class=""[^""]*(gmail_quote|gmail_attr)[^""]*""[^>]*>" +
            //    @"|<blockquote[^>]*>" +
            //    @"|<div[^>]*id=""appendonsend""[^>]*>" +
            //    @"|<div[^>]*border-top:\s*solid[^>]*>" +
            //    @"|<div[^>]*id=""divRplyFwdMsg""[^>]*>" +
            //    @"|<b>\s*From:\s*</b>",
            //    RegexOptions.IgnoreCase);

            //if (quoteMatch.Success)
            //    body = body.Substring(0, quoteMatch.Index);

            // hidden div remove
            body = Regex.Replace(
                body,
                @"<div[^>]*display\s*:\s*none[^>]*>.*?</div>",
                "",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            // tracking div remove
            body = Regex.Replace(
                body,
                @"<div[^>]*>.*?TRACKING_ID:[0-9a-fA-F\-]{36}.*?</div>",
                "",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            return body.Trim();
        }

        // =========================
        // plain text case
        // =========================
    //    var textPatterns = new[]
    //    {
    //    @"^On\s.+?wrote:",
    //    @"^-----Original Message-----",
    //    @"^\s*From:\s.*$",
    //    @"^\s*Sent:\s.*$",
    //    @"^\s*To:\s.*$",
    //    @"^\s*Subject:\s.*$",
    //    @"^\s*_{5,}\s*$",
    //    @"^\s*>.*$"
    //};

    //    int cutIndex = -1;

    //    foreach (var pattern in textPatterns)
    //    {
    //        var match = Regex.Match(
    //            body,
    //            pattern,
    //            RegexOptions.IgnoreCase | RegexOptions.Multiline);

    //        if (match.Success)
    //        {
    //            if (cutIndex == -1 || match.Index < cutIndex)
    //                cutIndex = match.Index;
    //        }
    //    }

    //    if (cutIndex > 0)
    //        body = body.Substring(0, cutIndex);

        // cleanup extra blank lines
        body = Regex.Replace(
            body,
            @"(\r?\n){3,}",
            Environment.NewLine + Environment.NewLine);

        return body.Trim();
    }
    private async Task<bool> SaveBounceIfNeededAsync(BounceSaveInput input)
    {
        if (input.BounceInfo == null || !input.BounceInfo.IsBounce)
            return false;

        Console.WriteLine("❌ Bounce mail detected");

        EmailLog? bouncedSent = null;

        // 1. Match by Original MessageId
        if (!string.IsNullOrWhiteSpace(input.BounceInfo.OriginalMessageId))
        {
            var originalMsgId = NormalizeMessageId(input.BounceInfo.OriginalMessageId);

            bouncedSent = await _context.EmailLogs
                .FirstOrDefaultAsync(x =>
                    x.MessageId == originalMsgId &&
                    x.ClientId == input.ClientId);
        }

        // 2. Match by InReplyTo
        if (bouncedSent == null && !string.IsNullOrWhiteSpace(input.InReplyTo))
        {
            bouncedSent = await _context.EmailLogs
                .FirstOrDefaultAsync(x =>
                    x.MessageId == input.InReplyTo &&
                    x.ClientId == input.ClientId);
        }

        // 3. Match by References
        if (bouncedSent == null && input.ReferenceIds.Any())
        {
            foreach (var refId in input.ReferenceIds)
            {
                bouncedSent = await _context.EmailLogs
                    .FirstOrDefaultAsync(x =>
                        x.MessageId == refId &&
                        x.ClientId == input.ClientId);

                if (bouncedSent != null)
                    break;
            }
        }

        // 4. Match by recipient email fallback
        if (bouncedSent == null &&
            !string.IsNullOrWhiteSpace(input.BounceInfo.RecipientEmail))
        {
            bouncedSent = await _context.EmailLogs
                .Where(x =>
                    x.ClientId == input.ClientId &&
                    x.ToEmail == input.BounceInfo.RecipientEmail)
                .OrderByDescending(x => x.SentAt)
                .FirstOrDefaultAsync();
        }

        bool alreadyExists = await _context.EmailBounces
            .AnyAsync(x =>
                x.BounceMessageId == input.BounceMessageId ||
                (
                    input.AlternateBounceMessageId != null &&
                    x.BounceMessageId == input.AlternateBounceMessageId
                ));

        if (alreadyExists)
        {
            Console.WriteLine("⚠️ Duplicate bounce skipped");
            return true;
        }

        var bounceEntity = new EmailBounce
        {
            ClientId = bouncedSent?.ClientId ?? input.ClientId,

            TrackingId = bouncedSent?.TrackingId ?? input.TrackingId,

            EmailLogId = bouncedSent?.Id,

            BounceMessageId = input.BounceMessageId,

            OriginalMessageId = input.BounceInfo.OriginalMessageId,

            RecipientEmail = input.BounceInfo.RecipientEmail ?? bouncedSent?.ToEmail,

            BounceType = input.BounceInfo.BounceType,

            Action = input.BounceInfo.Action,

            StatusCode = input.BounceInfo.StatusCode,

            DiagnosticCode = input.BounceInfo.DiagnosticCode,

            RemoteServer = input.BounceInfo.RemoteServer,

            Reason = input.BounceInfo.Reason,

            Provider = input.Provider,

            BounceDate = input.BounceDate,

            RawHeaders = input.RawHeaders,

            RawBody = input.RawBody,

            CreatedAt = DateTime.UtcNow
        };

        _context.EmailBounces.Add(bounceEntity);
        _context.Notifications.Add(new Notification
        {
            ClientId = bounceEntity.ClientId,
            ContactId = bouncedSent?.ContactId,
            Email = bounceEntity.RecipientEmail ?? bouncedSent?.ToEmail ?? "",
            Source = nameof(NotificationSource.BounceBack),
            CreatedAt = DateTime.UtcNow
        });

        if (bouncedSent != null)
        {
            bouncedSent.IsBounced = true;
            bouncedSent.BounceReason = input.BounceInfo.Reason;
            bouncedSent.BounceDate = input.BounceDate;

            _context.EmailLogs.Update(bouncedSent);

            var clientHasBounceBackDisabled = await _context.ClientDetails
                .AsNoTracking()
                .AnyAsync(x => x.Id == input.ClientId && !x.BounceBack);

            if (clientHasBounceBackDisabled && bouncedSent.TrackingId != null)
            {
                var replyAlreadyExists = await _context.EmailReplies
                    .AnyAsync(x =>
                        x.ClientId == input.ClientId &&
                        (x.MessageId == input.BounceMessageId ||
                         (input.AlternateBounceMessageId != null &&
                          x.MessageId == input.AlternateBounceMessageId)));

                if (!replyAlreadyExists)
                {
                    _context.EmailReplies.Add(new EmailReplies
                    {
                        ClientId = input.ClientId,
                        ContactId = bouncedSent.ContactId,
                        CampaignId = bouncedSent.CampaignId,
                        Inboxid = input.InboxId,
                        MessageId = input.BounceMessageId,
                        InReplyTo = bouncedSent.MessageId,
                        Provider = input.Provider,
                        FromEmail = "mailer-daemon",
                        FromName = "Mail Delivery System",
                        ToEmail = bouncedSent.SenderEmailId,
                        Subject = $"Bounce: {bouncedSent.Subject}",
                        Body = ReplaceUnavailableBounceIcons(
                            input.RawBody ?? input.BounceInfo.Reason ??
                            input.BounceInfo.DiagnosticCode ?? "Email delivery failed."),
                        ThreadId = bouncedSent.ThreadId,
                        TrackingId = bouncedSent.TrackingId,
                        Date = input.BounceDate,
                        IsRead = false,
                        IsDeleted = false,
                        CreatedAt = DateTime.UtcNow
                    });
                }
            }
        }

        await _context.SaveChangesAsync();

        Console.WriteLine("💾 Bounce saved");

        // An unknown-mailbox bounce is the strongest evidence there is that
        // an address was built wrong. The pattern service ignores every other
        // kind of bounce, and never throws.
        await _patterns.LearnFromBounceAsync(
            bounceEntity.RecipientEmail,
            bounceEntity.StatusCode,
            bounceEntity.BounceType,
            bouncedSent?.ContactId,
            bouncedSent?.EmailRecipientName);

        return true;
    }

    private static string ReplaceUnavailableBounceIcons(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return body;

        const string unavailableIconPattern =
            "<img\\b(?=[^>]*(?:\\bsrc\\s*=\\s*['\"]cid:|\\balt\\s*=\\s*['\"]Error Icon['\"]))[^>]*>";

        const string websiteSafeIcon =
            "<span aria-label=\"Delivery error\" " +
            "style=\"display:inline-flex;align-items:center;justify-content:center;" +
            "width:44px;height:44px;border:4px solid #f9a825;color:#f9a825;" +
            "font-size:30px;font-weight:700;line-height:1;box-sizing:border-box;\">!</span>";

        return Regex.Replace(
            body,
            unavailableIconPattern,
            websiteSafeIcon,
            RegexOptions.IgnoreCase);
    }
}
