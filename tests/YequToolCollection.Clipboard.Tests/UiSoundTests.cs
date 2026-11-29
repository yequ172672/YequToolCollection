using System.Buffers.Binary;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

[Collection(WindowsDesktopCollection.Name)]
public sealed class UiSoundTests
{
    [Fact]
    public async Task UI_sound_obeys_volume_and_separate_paste_preference()
    {
        var played = new List<byte[]>();
        await using (var sound = new Win32UiSound(played.Add))
        {
            var onlyCopy = new AppSettings(new Dictionary<string, string>
            {
                ["app.sound_enabled"] = "true", ["app.sound_paste_enabled"] = "false", ["app.sound_volume"] = "0.25"
            });
            sound.Play(UiSoundKind.Copy, new AppSettings());
            sound.Play(UiSoundKind.Paste, onlyCopy);
            sound.Play(UiSoundKind.Copy, 0);
            sound.Play(UiSoundKind.Copy, onlyCopy);
            sound.Play(UiSoundKind.Paste, new AppSettings(new Dictionary<string, string>
            {
                ["app.sound_enabled"] = "true", ["app.sound_volume"] = "1"
            }));
        }
        Assert.Equal(2, played.Count);
        byte[] original = Win32UiSound.Asset("copy");
        int pcm = original.AsSpan().IndexOf("data"u8) + 8;
        Assert.True(pcm >= 20);
        Assert.Equal(original[..pcm], played[0][..pcm]);
        Assert.Contains(Enumerable.Range(0, (original.Length - pcm) / 2), index =>
            Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(original.AsSpan(pcm + 2 * index))) >= 4);
        for (int index = pcm; index + 1 < original.Length; index += 2)
            Assert.Equal((short)(BinaryPrimitives.ReadInt16LittleEndian(original.AsSpan(index)) * 0.25),
                BinaryPrimitives.ReadInt16LittleEndian(played[0].AsSpan(index)));
        Assert.Equal(Win32UiSound.Asset("paste"), played[1]);
        Assert.Throws<InvalidDataException>(() => Win32UiSound.Scale([1, 2, 3], 0.5));
    }

}

[CollectionDefinition(Name)]
public sealed class WindowsDesktopCollection
{
    public const string Name = "Windows desktop";
}
