using System.Data;
using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;

namespace PitchGenApi.Services;

internal sealed class ClientPurgeCollisionException : Exception { }

internal static class ClientPurgeService
{
    // Modern ClientDetails ownership only. Legacy account tables and shared catalogs have no safe join.
    private static readonly (string Table, string Column)[] DirectChildTables =
    {
        ("auth_sessions", "ClientId"),
        ("notification_preferences", "ClientId"),
        ("Notification", "ClientId"),
        ("contact_custom_field_values", "client_id"),
        ("crm_favorite_contacts", "client_id"),
        ("contact_original_values", "client_id"),
        ("ccfv_bkp_event_1795_20261119", "client_id"),
        ("CampaignConversations", "ClientId"),
        ("CampaignTemplates", "ClientId"),
        ("CampaignTemplates_Old", "ClientId"),
        ("company_intelligence", "client_id"),
        ("contact_fit_briefs", "client_id"),
        ("contact_validations", "client_id"),
        ("crm_column_preferences", "client_id"),
        ("crm_favorite_collections", "client_id"),
        ("crm_system_field_order", "client_id"),
        ("DomainEmailVerification", "ClientId"),
        ("DomainVerification", "ClientId"),
        ("EmailBounces", "ClientId"),
        ("email_pattern_pending", "client_id"),
        ("EmailLogs", "ClientId"),
        ("EmailOAuthTokens", "ClientId"),
        ("EmailReplies", "ClientId"),
        ("EmailSignatures", "ClientId"),
        ("EmailTrackingLogs", "ClientId"),
        ("enrichment_presets", "client_id"),
        ("FinalUserCredit", "ClientId"),
        ("Inboxcredentials", "ClientId"),
        ("InboxEmails", "ClientId"),
        ("KraftHistory", "ClientId"),
        ("Notes", "ClientId"),
        ("OutgoingMailboxGroups", "ClientId"),
        ("PinnedEmails", "ClientId"),
        ("SequenceSteps", "ClientId"),
        ("SmtpCredentials", "ClientId"),
        ("ToneSettings", "ClientId"),
        ("UnlockedContacts", "ClientId"),
        ("UnsubscribedContacts", "ClientId"),
        ("UnsubscribeTokens", "ClientId"),
        ("UserCredits", "ClientId"),
        ("UserDateTimeSettings", "ClientId"),
        ("linkedin_messages", "client_id"),
        ("website_api_keys", "client_id"),
        ("user_qa_questions", "client_id"),
        ("contact_validation_jobs", "client_id"),
        ("BccEmail", "ClinteId"),
        ("Settingspg", "ClientId")
    };

    public static async Task<Dictionary<string, int>?> DeleteAsync(
        AppDbContext db, int clientId, CancellationToken cancellationToken)
    {
        db.Database.SetCommandTimeout(300);
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(
                IsolationLevel.Serializable, cancellationToken);

            if (!await db.ClientDetails.AnyAsync(client => client.Id == clientId, cancellationToken))
                return null;
            if (await db.tbl_clientdetails.AnyAsync(client => client.ClientID == clientId, cancellationToken))
                throw new ClientPurgeCollisionException();

            var deleted = new Dictionary<string, int>();

            async Task Delete(string table, string sql)
            {
                deleted[table] = await db.Database.ExecuteSqlRawAsync(
                    sql, new object[] { clientId }, cancellationToken);
            }

            async Task DeleteByClient(string table, string column = "ClientId") =>
                await Delete(table, $"DELETE FROM [dbo].[{table}] WHERE [{column}] = @p0");

            // Rows without a client column must be removed while their parent rows still exist.
            await Delete("EmailAttachments", """
                DELETE FROM [dbo].[EmailAttachments] WHERE [MessageId] IN (
                    SELECT [MessageId] FROM [dbo].[EmailLogs] WHERE [ClientId] = @p0 AND [MessageId] IS NOT NULL
                    UNION SELECT [MessageId] FROM [dbo].[EmailReplies] WHERE [ClientId] = @p0 AND [MessageId] IS NOT NULL
                    UNION SELECT [MessageId] FROM [dbo].[InboxEmails] WHERE [ClientId] = @p0 AND [MessageId] IS NOT NULL)
                AND NOT EXISTS (SELECT 1 FROM [dbo].[EmailLogs] e WHERE e.[MessageId] = [EmailAttachments].[MessageId] AND e.[ClientId] <> @p0)
                AND NOT EXISTS (SELECT 1 FROM [dbo].[EmailReplies] e WHERE e.[MessageId] = [EmailAttachments].[MessageId] AND e.[ClientId] <> @p0)
                AND NOT EXISTS (SELECT 1 FROM [dbo].[InboxEmails] e WHERE e.[MessageId] = [EmailAttachments].[MessageId] AND e.[ClientId] <> @p0)
                """);
            await Delete("ContactAttachments", """
                DELETE a FROM [dbo].[ContactAttachments] a
                JOIN [dbo].[contacts] c ON c.[id] = a.[ContactId]
                JOIN [dbo].[data_files] d ON d.[id] = c.[data_file_id]
                WHERE d.[client_id] = @p0
                """);
            await Delete("contact_validation_job_items", """
                DELETE i FROM [dbo].[contact_validation_job_items] i
                WHERE EXISTS (SELECT 1 FROM [dbo].[contact_validation_jobs] j
                              WHERE j.[id] = i.[job_id] AND j.[client_id] = @p0)
                   OR EXISTS (SELECT 1 FROM [dbo].[contacts] c JOIN [dbo].[data_files] d ON d.[id] = c.[data_file_id]
                              WHERE c.[id] = i.[contact_id] AND d.[client_id] = @p0)
                """);
            await Delete("EmailOtpVerifications", """
                DELETE o FROM [dbo].[EmailOtpVerifications] o
                WHERE EXISTS (SELECT 1 FROM [dbo].[ClientDetails] c
                              WHERE c.[Id] = @p0 AND c.[Email] = o.[Email])
                """);
            await Delete("TempRegisterData", """
                DELETE r FROM [dbo].[TempRegisterData] r
                WHERE EXISTS (SELECT 1 FROM [dbo].[ClientDetails] c
                              WHERE c.[Id] = @p0 AND c.[Email] = r.[Email])
                """);
            await Delete("OutgoingMailboxGroupMembers", """
                DELETE m FROM [dbo].[OutgoingMailboxGroupMembers] m
                JOIN [dbo].[OutgoingMailboxGroups] g ON g.[Id] = m.[GroupId]
                WHERE g.[ClientId] = @p0
                """);
            await Delete("crm_view_datafiles", """
                DELETE x FROM [dbo].[crm_view_datafiles] x
                WHERE EXISTS (SELECT 1 FROM [dbo].[crm_views] v WHERE v.[id] = x.[view_id] AND v.[client_id] = @p0)
                   OR EXISTS (SELECT 1 FROM [dbo].[data_files] d WHERE d.[id] = x.[datafile_id] AND d.[client_id] = @p0)
                """);
            await Delete("crm_view_excluded_datafiles", """
                DELETE x FROM [dbo].[crm_view_excluded_datafiles] x
                WHERE EXISTS (SELECT 1 FROM [dbo].[crm_views] v WHERE v.[id] = x.[view_id] AND v.[client_id] = @p0)
                   OR EXISTS (SELECT 1 FROM [dbo].[data_files] d WHERE d.[id] = x.[datafile_id] AND d.[client_id] = @p0)
                """);
            await Delete("crm_view_segments", """
                DELETE x FROM [dbo].[crm_view_segments] x
                WHERE EXISTS (SELECT 1 FROM [dbo].[crm_views] v WHERE v.[id] = x.[view_id] AND v.[client_id] = @p0)
                   OR EXISTS (SELECT 1 FROM [dbo].[Segments] s WHERE s.[Id] = x.[segment_id] AND s.[ClientId] = @p0)
                """);
            await Delete("SegmentContacts", """
                DELETE x FROM [dbo].[SegmentContacts] x
                WHERE EXISTS (SELECT 1 FROM [dbo].[Segments] s WHERE s.[Id] = x.[SegmentId] AND s.[ClientId] = @p0)
                   OR EXISTS (SELECT 1 FROM [dbo].[contacts] c JOIN [dbo].[data_files] d ON d.[id] = c.[data_file_id]
                              WHERE c.[id] = x.[ContactId] AND d.[client_id] = @p0)
                """);

            // Explicit table/column pairs keep the SQL identifiers independent of request data.
            foreach (var (table, column) in DirectChildTables)
                await DeleteByClient(table, column);
            await Delete("StripeSubscription",
                "DELETE FROM [dbo].[StripeSubscription] WHERE [UserId] = CONVERT(varchar(20), @p0)");

            await Delete("contacts", """
                DELETE c FROM [dbo].[contacts] c
                JOIN [dbo].[data_files] d ON d.[id] = c.[data_file_id]
                WHERE d.[client_id] = @p0
                """);
            await DeleteByClient("Campaigns");
            await DeleteByClient("crm_views", "client_id");
            await DeleteByClient("Segments");
            await DeleteByClient("crm_custom_fields", "client_id");
            await DeleteByClient("crm_custom_field_groups", "client_id");
            await DeleteByClient("data_files", "client_id");
            await DeleteByClient("crm_contact_list_categories", "client_id");
            await DeleteByClient("Prompts", "UserId");
            await DeleteByClient("ClientDetails", "Id");

            await transaction.CommitAsync(cancellationToken);
            return deleted;
        });
    }
}
