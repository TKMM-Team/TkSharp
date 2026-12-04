using BntxSharp;
using TkSharp.Core;
using TkSharp.Core.IO.Buffers;
using TkSharp.Core.Models;

namespace TkSharp.Merging.Mergers;

public sealed class BntxMerger(ITkRom rom) : ITkMerger
{
    public MergeResult Merge(TkChangelogEntry entry, RentedBuffers<byte> inputs, ArraySegment<byte> vanillaData, Stream output)
    {
        var vanillaBntx = BntxFile.Load(vanillaData);

        for (var i = 0; i < inputs.Count; i++) {
            var changelogBntx = BntxFile.Load(inputs[i].Segment);
            ApplyTextures(entry.Canonical, vanillaBntx, changelogBntx.Textures);
        }

        vanillaBntx.Save(output);
        return MergeResult.Default;
    }

    public MergeResult Merge(TkChangelogEntry entry, IEnumerable<ArraySegment<byte>> inputs, ArraySegment<byte> vanillaData, Stream output)
    {
        var vanillaBntx = BntxFile.Load(vanillaData);

        foreach (var input in inputs) {
            var changelogBntx = BntxFile.Load(input);
            ApplyTextures(entry.Canonical, vanillaBntx, changelogBntx.Textures);
        }

        vanillaBntx.Save(output);
        return MergeResult.Default;
    }

    public MergeResult MergeSingle(TkChangelogEntry entry, ArraySegment<byte> input, ArraySegment<byte> @base, Stream output)
    {
        var vanillaBntx = BntxFile.Load(@base);
        var changelogBntx = BntxFile.Load(input);

        ApplyTextures(entry.Canonical, vanillaBntx, changelogBntx.Textures);
        vanillaBntx.Save(output);
        return MergeResult.Default;
    }

    private void ApplyTextures(string bntxCanonical, BntxFile targetBntx, IList<BntxTexture> texturesToApply)
    {
        Dictionary<string, int> indexByName = new(StringComparer.Ordinal);
        for (var i = 0; i < targetBntx.Textures.Count; i++) {
            indexByName[targetBntx.Textures[i].Name] = i;
        }

        foreach (var texture in texturesToApply) {
            var textureCanonical = $"{bntxCanonical}/{texture.Name}";
            if (rom.IsVanillaAnyVersion(textureCanonical, texture.Data)) {
                continue;
            }

            if (indexByName.TryGetValue(texture.Name, out var index)) {
                targetBntx.Textures[index] = texture;
                continue;
            }

            indexByName[texture.Name] = targetBntx.Textures.Count;
            targetBntx.Textures.Add(texture);
        }
    }
}
