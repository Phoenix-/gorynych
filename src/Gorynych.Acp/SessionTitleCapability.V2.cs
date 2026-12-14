using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Gorynych.Acp.V2;

// Not present in schema/acp/v2.0.0-beta.5/schema.json (ACP schema-v2.0.0-beta.5).
public sealed partial class SessionCapabilities
{
    [JsonPropertyName("title")]
    public JsonObject? Title { get; set; }
}

