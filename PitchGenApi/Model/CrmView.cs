using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PitchGenApi.Model
{
    [Table("crm_views")]
    public class CrmView
    {
        [Key]
        public int id { get; set; }

        public int client_id { get; set; }
        public int? category_id { get; set; }

        public string name { get; set; }

        public string description { get; set; }

        public string filters_json { get; set; }

        public DateTime created_at { get; set; }
        public bool use_all_datafiles { get; set; } // NEW
        public string? sort_key { get; set; }
        public string? sort_direction { get; set; }
        public int? cached_contact_count { get; set; }
        public DateTime? count_updated_at { get; set; }
    }
}
