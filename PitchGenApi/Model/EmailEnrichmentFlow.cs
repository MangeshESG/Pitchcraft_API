using System.Text.Json;
using System.Text.Json.Serialization;

namespace PitchGenApi.Model
{
    /// <summary>
    /// A preset drawn as a branching flow rather than a list.
    ///
    /// Every stage has two exits: one taken when it produced (or, for
    /// verification, confirmed) an address, and one taken when it did not.
    /// Each exit points at another node, which is either a further stage or
    /// one of the two endings. A stage that is skipped or fails - no LinkedIn
    /// URL, no API key, a timeout - takes the "no" exit, because it did not
    /// produce anything either.
    ///
    /// A stage may appear more than once (email verification after each
    /// finder is the usual reason), and two exits may lead into the same
    /// node. Loops are refused when the flow is saved, so a run always ends.
    ///
    /// Stored as JSON on the preset (<c>flow_json</c>) and copied onto a bulk
    /// run, exactly like the plain stage list. A preset with no flow keeps
    /// running its list the way it always has.
    /// </summary>
    public sealed class EmailEnrichmentFlow
    {
        /// <summary>Bumped only if the shape changes in a way old readers cannot follow.</summary>
        [JsonPropertyName("version")]
        public int Version { get; set; } = 1;

        /// <summary>The id of the first node to run. Must be a stage node.</summary>
        [JsonPropertyName("start")]
        public string Start { get; set; } = "";

        [JsonPropertyName("nodes")]
        public List<EmailFlowNode> Nodes { get; set; } = new();

        /// <summary>Where the editor drew the Start marker. Not read by the run.</summary>
        [JsonPropertyName("startX")]
        public double StartX { get; set; }

        [JsonPropertyName("startY")]
        public double StartY { get; set; }
    }

    public sealed class EmailFlowNode
    {
        /// <summary>Unique within the flow. Chosen by the editor; any short string.</summary>
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        /// <summary>One of <see cref="EmailFlowNodeTypes"/>.</summary>
        [JsonPropertyName("type")]
        public string Type { get; set; } = EmailFlowNodeTypes.Stage;

        /// <summary>A key from <see cref="EmailEnrichmentStages"/>. Only on a stage node.</summary>
        [JsonPropertyName("stage")]
        public string? Stage { get; set; }

        /// <summary>The node to go to when this stage found (or verified) an address.</summary>
        [JsonPropertyName("onYes")]
        public string? OnYes { get; set; }

        /// <summary>The node to go to when it did not, or was skipped, or failed.</summary>
        [JsonPropertyName("onNo")]
        public string? OnNo { get; set; }

        /// <summary>Where the editor drew it. Not read by the run.</summary>
        [JsonPropertyName("x")]
        public double X { get; set; }

        [JsonPropertyName("y")]
        public double Y { get; set; }
    }

    public static class EmailFlowNodeTypes
    {
        /// <summary>Runs one stage, then follows its yes or no exit.</summary>
        public const string Stage = "stage";

        /// <summary>Ending: return the best address found so far.</summary>
        public const string EndFound = "end_found";

        /// <summary>Ending: return no address, whatever was found on the way. No credit is used.</summary>
        public const string EndNone = "end_none";

        public static bool IsEnding(string? type) => type == EndFound || type == EndNone;

        public static bool IsKnown(string? type) => type == Stage || IsEnding(type);
    }

    /// <summary>Reading, checking and summarising flows.</summary>
    public static class EmailEnrichmentFlows
    {
        /// <summary>Generous for a drawing, small enough that a run can never wander.</summary>
        public const int MaxNodes = 60;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        /// <summary>The flow stored in a column, or null when there is none or it cannot be read.</summary>
        public static EmailEnrichmentFlow? Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            try
            {
                return JsonSerializer.Deserialize<EmailEnrichmentFlow>(json, JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static string Serialize(EmailEnrichmentFlow flow) => JsonSerializer.Serialize(flow);

        /// <summary>
        /// Everything wrong with a flow, in words a person can act on. Empty
        /// means it can be saved and run.
        ///
        /// An exit left unconnected is allowed here and treated as "end with
        /// the best address so far" when the run reaches it - the editor warns
        /// about it, but a half-drawn flow is still a valid one.
        /// </summary>
        public static List<string> Validate(EmailEnrichmentFlow? flow)
        {
            var errors = new List<string>();

            if (flow == null)
            {
                errors.Add("The flow is empty.");
                return errors;
            }

            if (flow.Nodes == null || flow.Nodes.Count == 0)
            {
                errors.Add("The flow has no stages.");
                return errors;
            }

            if (flow.Nodes.Count > MaxNodes)
                errors.Add($"A flow can have at most {MaxNodes} boxes.");

            var byId = new Dictionary<string, EmailFlowNode>(StringComparer.Ordinal);

            foreach (var node in flow.Nodes)
            {
                if (string.IsNullOrWhiteSpace(node.Id))
                {
                    errors.Add("Every box in the flow needs an id.");
                    continue;
                }

                if (!byId.TryAdd(node.Id, node))
                    errors.Add($"Two boxes share the id '{node.Id}'.");

                if (!EmailFlowNodeTypes.IsKnown(node.Type))
                    errors.Add($"Box '{node.Id}' has an unknown type '{node.Type}'.");
                else if (node.Type == EmailFlowNodeTypes.Stage && !EmailEnrichmentStages.IsKnown(node.Stage))
                    errors.Add($"Box '{node.Id}' runs an unknown stage '{node.Stage}'.");
            }

            if (errors.Count > 0)
                return errors;

            if (!byId.TryGetValue(flow.Start ?? "", out var start))
                errors.Add("The flow does not say which stage runs first.");
            else if (start.Type != EmailFlowNodeTypes.Stage)
                errors.Add("The flow has to start with a stage, not an ending.");

            foreach (var node in flow.Nodes.Where(n => n.Type == EmailFlowNodeTypes.Stage))
            {
                foreach (var target in new[] { node.OnYes, node.OnNo })
                {
                    if (string.IsNullOrEmpty(target))
                        continue;

                    if (!byId.ContainsKey(target))
                        errors.Add($"{LabelOf(node)} points at a box that is not in the flow.");
                    else if (target == node.Id)
                        errors.Add($"{LabelOf(node)} points back at itself.");
                }
            }

            if (errors.Count > 0)
                return errors;

            if (HasLoop(flow, byId))
                errors.Add("The flow loops back on itself. Every path has to end.");

            return errors;
        }

        /// <summary>
        /// The stages the flow can reach, each once, in the order a reader
        /// meets them going down the drawing. What a bulk run records as its
        /// stage list, so its progress panel has a row for each.
        /// </summary>
        public static List<string> StageKeys(EmailEnrichmentFlow flow)
        {
            var byId = flow.Nodes
                .Where(n => !string.IsNullOrEmpty(n.Id))
                .GroupBy(n => n.Id)
                .ToDictionary(g => g.Key, g => g.First());

            var keys = new List<string>();
            var seen = new HashSet<string>();
            var queue = new Queue<string>();

            if (!string.IsNullOrEmpty(flow.Start))
                queue.Enqueue(flow.Start);

            while (queue.Count > 0)
            {
                var id = queue.Dequeue();

                if (!seen.Add(id) || !byId.TryGetValue(id, out var node))
                    continue;

                if (node.Type != EmailFlowNodeTypes.Stage)
                    continue;

                if (EmailEnrichmentStages.IsKnown(node.Stage) && !keys.Contains(node.Stage!))
                    keys.Add(node.Stage!);

                if (!string.IsNullOrEmpty(node.OnYes)) queue.Enqueue(node.OnYes);
                if (!string.IsNullOrEmpty(node.OnNo)) queue.Enqueue(node.OnNo);
            }

            return keys;
        }

        private static string LabelOf(EmailFlowNode node) =>
            "'" + EmailEnrichmentStages.LabelOf(node.Stage) + "'";

        private static bool HasLoop(EmailEnrichmentFlow flow, Dictionary<string, EmailFlowNode> byId)
        {
            // 0 = not visited, 1 = on the current path, 2 = done.
            var state = new Dictionary<string, int>();

            bool Visit(string id)
            {
                state.TryGetValue(id, out var s);

                if (s == 1) return true;
                if (s == 2) return false;

                state[id] = 1;

                var node = byId[id];

                foreach (var next in new[] { node.OnYes, node.OnNo })
                {
                    if (!string.IsNullOrEmpty(next) && byId.ContainsKey(next) && Visit(next))
                        return true;
                }

                state[id] = 2;
                return false;
            }

            return flow.Nodes.Any(n => Visit(n.Id));
        }
    }
}
