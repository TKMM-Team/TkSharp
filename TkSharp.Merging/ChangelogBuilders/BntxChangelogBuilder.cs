using BntxSharp;
using TkSharp.Core;

namespace TkSharp.Merging.ChangelogBuilders;

public sealed class BntxChangelogBuilder(ITkRom tk, bool disposeTkRom) : ITkChangelogBuilder
{
    public bool CanProcessWithoutVanilla => true;

    public bool Build(string canonical, in TkPath path, in TkChangelogBuilderFlags flags, ArraySegment<byte> srcBuffer,
        ArraySegment<byte> vanillaBuffer, OpenWriteChangelog openWrite, int gameVersion)
    {
        var bntx = BntxFile.Load(srcBuffer);

        List<BntxTexture> nonVanillaTextures = [];

        foreach (var texture in bntx.Textures) {
            var textureCanonical = $"{canonical}/{texture.Name}";

            if (tk.IsVanillaAnyVersion(textureCanonical, texture.Data)) {
                continue;
            }
            
            nonVanillaTextures.Add(texture);
        }

        if (nonVanillaTextures.Count == 0) {
            return false;
        }

        bntx.Textures.Clear();
        bntx.Textures.AddRange(nonVanillaTextures);

        using var output = openWrite(path, canonical);
        bntx.Save(output);
        return true;
    }

    public void Dispose()
    {
        if (disposeTkRom) {
            tk.Dispose();
        }
    }
}