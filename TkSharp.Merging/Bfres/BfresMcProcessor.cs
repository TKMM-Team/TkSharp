using BfresSharp;
using BfresSharp.Model;
using McSharp;
using TkSharp.Core;

namespace TkSharp.Merging.Bfres;

public sealed class BfresMcProcessor(ITkRom rom)
{
    private const string SHADER_STRING_CANONICAL = "Shader/ExternalBinaryString.bfres.mc";

    private static readonly EncoderOptions McOptions = new() { ZstdLevel = 20 };

    private readonly Lock _processLock = new();
    private bool _stringCacheLoaded;
    private ResDict<ulong>? _externalStringHashes;

    public static bool IsTarget(in TkPath path)
        => path.Extension is ".mc"
           || (path.Extension is ".bfres" && path.Attributes.HasFlag(TkFileAttributes.HasMcExtension));

    public byte[]? ProcessIfChanged(ArraySegment<byte> mcData)
    {
        lock (_processLock) {
            EnsureStringCacheLoaded();

            if (!TryOpenResFile(mcData, out var resFile)) {
                return null;
            }

            if (resFile.Models.Values.All(m => m.Shapes.Count == 0)) {
                return null;
            }

            var changed = BfresCleaner.RemoveUnusedMaterials(resFile);
            changed |= BfresUpdater.Apply(resFile, rom, _externalStringHashes);

            if (!changed) {
                return null;
            }

            return McEncoder.Repack(mcData, BfresFile.Write(resFile), McOptions);
        }
    }

    private void EnsureStringCacheLoaded()
    {
        if (_stringCacheLoaded) {
            return;
        }

        using var vanilla = rom.GetVanilla(SHADER_STRING_CANONICAL, out _);

        if (!vanilla.IsEmpty) {
            _externalStringHashes = BfresFile.Read(vanilla.Segment).ExternalStringHashes;
        }

        _stringCacheLoaded = true;
    }

    private static bool TryOpenResFile(ArraySegment<byte> mcData, out ResFile resFile)
    {
        try {
            resFile = BfresFile.Read(mcData);
            return true;
        }
        catch {
            resFile = null!;
            return false;
        }
    }
}
