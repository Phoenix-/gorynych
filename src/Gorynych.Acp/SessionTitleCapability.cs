using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Gorynych.Acp;

// Not present in schema/acp/v1.35.0/schema.json (ACP schema-v1.35.0).
public sealed partial class SessionCapabilities
{
    [JsonPropertyName("title")]
    public JsonObject? Title { get; set; }
}

