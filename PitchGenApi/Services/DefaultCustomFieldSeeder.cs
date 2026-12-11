using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;
using PitchGenApi.Model;
using PitchGenApi.Models;

namespace PitchGenApi.Services
{
    public class DefaultCustomFieldSeeder
    {
        private readonly AppDbContext _context;

        public DefaultCustomFieldSeeder(AppDbContext context)
        {
            _context = context;
        }

        public async Task SeedAsync(int clientId)
        {
            var now = DateTime.UtcNow;

            var defaults = new List<CrmCustomField>
            {
                Dropdown(clientId, "Status", "status", new[]
                {
                    "DNC",
                    "Strong follow-up",
                    "Follow-up",
                    "Transferred to another",
                    "Keep for marketing"
                }, now),

                Field(clientId, "When to follow up", "when_to_follow_up", "date", now),

                Dropdown(clientId, "Account", "account", new[]
                {
                    "Company/Division 1",
                    "Company/Division 2",
                    "Company/Division 3"
                }, now),

                Dropdown(clientId, "Contact type", "contact_type", new[]
                {
                    "Client",
                    "Prospect",
                    "Former client",
                    "Former prospect",
                    "Supplier"
                }, now),

                Dropdown(clientId, "Source", "source", new[]
                {
                    "Email campaign",
                    "Google search",
                    "Google AdWords",
                    "LinkedIn",
                    "Referral",
                    "Unknown",
                    "Referral from internal",
                    "Email - single",
                    "Online form"
                }, now),

                Dropdown(clientId, "LinkedIn connection", "linkedin_connection", new[]
                {
                    "Requested",
                    "Accepted",
                    "Requested - checked my profile"
                }, now),

                Field(clientId, "Changed job title", "changed_job_title", "boolean", now),

                Field(clientId, "Changed employer", "changed_employer", "boolean", now),

                Field(clientId, "Next step", "next_step", "longtext", now),

                Dropdown(clientId, "Owner", "owner", new[]
                {
                    "John D",
                    "Jane D"
                }, now),

                Dropdown(clientId, "Invoicing", "invoicing", new[]
                {
                    "To be invoiced",
                    "Invoice(s) sent - outstanding",
                    "Invoice(s) paid - nothing outstanding"
                }, now),

                Dropdown(clientId, "Stage", "stage", new[]
                {
                    "Initial enquiry received",
                    "Initial enquiry responded to",
                    "Ongoing discussions",
                    "Closed - won",
                    "Closed - lost",
                    "To up/cross-sell",
                    "Closing",
                    "Initial email sent",
                    "Initial email opened",
                    "Initial email clicked",
                    "LinkedIn long message sent"
                }, now),

                Field(clientId, "Scope", "scope", "number", now),

                Dropdown(clientId, "DNC reason", "dnc_reason", new[]
                {
                    "Unsubscribed",
                    "Bounceback",
                    "Business reason"
                }, now)
            };

            var existingKeys = await _context.crm_custom_fields
                .Where(x => x.client_id == clientId)
                .Select(x => x.field_key)
                .ToListAsync();

            var fieldsToAdd = defaults
                .Where(x => !existingKeys.Contains(x.field_key))
                .ToList();

            if (!fieldsToAdd.Any())
                return;

            var personalOrder = new Dictionary<string, long>
            {
                ["linkedin_connection"] = 0,
                ["when_to_follow_up"] = 1,
                ["status"] = 2
            };
            var statusOrder = new Dictionary<string, long>
            {
                ["next_step"] = 0,
                ["account"] = 1,
                ["contact_type"] = 2,
                ["stage"] = 3,
                ["dnc_reason"] = 4
            };

            var statusFields = fieldsToAdd.Where(field => statusOrder.ContainsKey(field.field_key)).ToList();
            if (statusFields.Count > 0)
            {
                var statusGroup = await _context.crm_custom_field_groups
                    .FirstOrDefaultAsync(group => group.client_id == clientId && group.name == "Status");
                if (statusGroup == null)
                {
                    statusGroup = new CrmCustomFieldGroup
                    {
                        client_id = clientId,
                        name = "Status",
                        description = "Status etc",
                        sort_order = 0,
                        created_at = now,
                        updated_at = now
                    };
                    _context.crm_custom_field_groups.Add(statusGroup);
                    await _context.SaveChangesAsync();
                }

                foreach (var field in statusFields)
                {
                    field.group_id = statusGroup.id;
                    field.sort_order = statusOrder[field.field_key];
                }
            }

            foreach (var field in fieldsToAdd)
            {
                if (!personalOrder.TryGetValue(field.field_key, out var order)) continue;
                field.assigned_system_group_key = "personal";
                field.sort_order = order;
            }

            _context.crm_custom_fields.AddRange(fieldsToAdd);
            await _context.SaveChangesAsync();
        }

        private static CrmCustomField Field(
            int clientId,
            string name,
            string key,
            string type,
            DateTime now)
        {
            return new CrmCustomField
            {
                client_id = clientId,
                field_name = name,
                field_key = key,
                field_type = type,
                options_json = "[]",
                created_at = now
            };
        }

        private static CrmCustomField Dropdown(
            int clientId,
            string name,
            string key,
            string[] options,
            DateTime now)
        {
            return new CrmCustomField
            {
                client_id = clientId,
                field_name = name,
                field_key = key,
                field_type = "dropdown",
                options_json = JsonSerializer.Serialize(options),
                created_at = now
            };
        }
    }
}
