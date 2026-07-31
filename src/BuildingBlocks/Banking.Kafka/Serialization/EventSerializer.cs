using System.Text.Json;
using System.Text.Json.Serialization;

namespace Banking.Kafka;

/// <summary>
/// The single JSON configuration used for every event payload, in and out.
/// </summary>
/// <remarks>
/// <para>Producer and consumer MUST agree on casing and enum handling, so there is exactly one
/// <see cref="JsonSerializerOptions"/> instance and it is <c>static readonly</c>. Constructing
/// options per call is also a well-known performance trap: every new instance rebuilds and
/// re-caches the whole reflection-based contract model.</para>
///
/// <para><c>camelCase</c> for interoperability, and <b>no</b> <c>JsonIgnoreCondition.WhenWritingNull</c>:
/// an explicit <c>"causationId": null</c> is more useful to a consumer than a missing key, because
/// it distinguishes "known to be absent" from "this producer is too old to send it".</para>
/// </remarks>
public static class EventSerializer
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        // Unknown properties are IGNORED on read: that is what makes adding a field to a payload a
        // backward-compatible change for old consumers.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8Json) => JsonSerializer.Deserialize<T>(utf8Json, Options);
}
