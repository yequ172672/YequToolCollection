using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using YequToolCollection.Features.StartMenu.Tiles.Layout;
using YequToolCollection.Features.StartMenu.Tiles.Models;
using YequToolCollection.Features.StartMenu.Utilities;

namespace YequToolCollection.Features.StartMenu.Persistence;

public sealed class TileLayoutStore(string directoryPath)
{
    private readonly string FilePath = Path.Combine(directoryPath, "layout.json");
    internal const int CurrentVersion = 2;



    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public TileLayout? Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            var layout = Deserialize(File.ReadAllText(FilePath));
            if (layout is null)
            {
                return null;
            }

            return layout;
        }
        catch (IOException exception)
        {
            DiagnosticLog.Write($"Unable to load tile layout: {exception.Message}");
            return null;
        }
        catch (JsonException exception)
        {
            DiagnosticLog.Write($"Unable to parse tile layout: {exception.Message}");
            return null;
        }
        catch (UnauthorizedAccessException exception)
        {
            DiagnosticLog.Write($"Unable to read tile layout: {exception.Message}");
            return null;
        }
    }

    internal static string Serialize(TileLayout layout)
    {
        layout.Version = CurrentVersion;
        return JsonSerializer.Serialize(layout, JsonOptions);
    }

    internal static TileLayout? Deserialize(string json)
    {
        var layout = JsonSerializer.Deserialize<TileLayout>(json, JsonOptions);
        if (layout is null)
        {
            return null;
        }

        if (layout.Version < CurrentVersion)
        {
            // Version 1 stored GroupColumn in whole-group units. The first custom-grid
            // prototype could also persist partially converted values without a version.
            // Resetting outer cells lets the runtime repack the saved group order using
            // the actual DIP-derived workspace width without touching tile contents.
            foreach (var group in layout.Groups)
            {
                group.GroupColumn = -1;
                group.GroupRow = -1;
            }

            layout.Version = CurrentVersion;
        }

        foreach (var group in layout.Groups)
        {
            Win10GroupLayout.Normalize(group);
        }

        return layout;
    }

    public void Save(TileLayout layout) => TrySave(layout);

    internal bool TrySave(TileLayout layout)
    {
        try
        {
            Directory.CreateDirectory(directoryPath);
            var temporaryPath = FilePath + ".tmp";
            File.WriteAllText(temporaryPath, Serialize(layout));
            File.Move(temporaryPath, FilePath, true);
            return true;
        }
        catch (IOException exception)
        {
            DiagnosticLog.Write($"Unable to save tile layout: {exception.Message}");
        }
        catch (UnauthorizedAccessException exception)
        {
            DiagnosticLog.Write($"Unable to write tile layout: {exception.Message}");
        }

        return false;
    }
}
