using HotkeyChord = YequToolCollection.Contracts.Ipc.HotkeyChord;
using Xunit;
using YequToolCollection.Features.Clipboard.Infrastructure;

namespace YequToolCollection.Clipboard.Tests;

public sealed class HotkeyChordTests
{
    [Fact]
    public void Saved_WPF_key_names_keep_their_original_virtual_keys()
    {
        // Captured from KeyInterop before removing WPF from the test project.
        using var stream = typeof(HotkeyChordTests).Assembly.GetManifestResourceStream("LegacyWpfVirtualKeys.tsv")!;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            string[] columns = line.Split('\t');
            string name = columns[0];
            uint virtualKey = uint.Parse(columns[1], System.Globalization.CultureInfo.InvariantCulture);
            bool supported = columns[2] == "1";
            Assert.True(supported == HotkeyChord.TryParse("Ctrl+" + name, out uint modifiers, out uint actual), name);
            if (supported)
            {
                Assert.Equal(2u, modifiers);
                Assert.Equal(virtualKey, actual);
            }
        }
    }
}
