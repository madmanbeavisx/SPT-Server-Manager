using System.Reflection;
using System.Text.Json;

namespace Manager.Core.Updates;

/// <summary>The versions of SPT and Fika that a version of the manager was tested with. In versions.json.</summary>
public sealed record TestedPair(string Spt, string SptImage, string Fika)
{
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        WriteIndented = true,
        NewLine = "\n",
    };

    /// <summary>Of this version.</summary>
    public static TestedPair Current { get; } = ReadCurrent();

    /// <summary>Throws a <see cref="JsonException"/> if this is no pair.</summary>
    public static TestedPair Parse(string json) => JsonSerializer.Deserialize<TestedPair>(json, Format) ?? throw new JsonException();

    public override string ToString() => JsonSerializer.Serialize(this, Format) + "\n";

    private static TestedPair ReadCurrent()
    {
        using var file = Assembly.GetExecutingAssembly().GetManifestResourceStream("versions.json")!;
        using var reader = new StreamReader(file);
        return Parse(reader.ReadToEnd());
    }
}
