using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Manager.Core.Files;

/// <summary>Finds typing mistakes that would keep a program from reading its settings.</summary>
internal static class FileSyntax
{
    private static readonly JsonDocumentOptions Json = new()
    {
        CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, // Many mods allow both.
    };

    private const int DeepestYaml = 100;

    /// <summary>What is wrong, or null. Only JSON and YAML are checked.</summary>
    public static string? Mistake(string name, string text) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".json" or ".jsonc" => JsonMistake(text),
        ".yaml" or ".yml" => YamlMistake(text),
        _ => null,
    };

    private static string? JsonMistake(string text)
    {
        try
        {
            using var _ = JsonDocument.Parse(text, Json);
            return null;
        }
        catch (JsonException e)
        {
            return $"This is not valid JSON. Look at line {e.LineNumber + 1} and the one before it.";
        }
    }

    private static string? YamlMistake(string text)
    {
        try
        {
            // The next step calls itself for each level, so a mod's file could otherwise crash the manager.
            var parser = new Parser(new StringReader(text));
            for (var depth = 0; parser.MoveNext();)
                if ((depth += parser.Current!.NestingIncrease) > DeepestYaml) return "This YAML has too many levels.";
            new YamlStream().Load(new StringReader(text));
            return null;
        }
        catch (YamlException e)
        {
            return $"This is not valid YAML. Look at line {e.Start.Line} and the one before it.";
        }
    }
}
