using System.IO.Hashing;
using CommunityToolkit.HighPerformance.Buffers;
using LanguageExt;
using Microsoft.Extensions.Logging;
using RstbLibrary;
using TkSharp.Core;
using TkSharp.Core.Extensions;
using TkSharp.Core.IO.Buffers;
using TkSharp.Core.Models;
using TkSharp.Merging.Mergers;
using TkSharp.Merging.Models;
using TkSharp.Merging.PackFile;
using TkSharp.Merging.ResourceSizeTable;
using MergeTarget = (TkSharp.Core.Models.TkChangelogEntry Changelog, LanguageExt.Either<(TkSharp.Merging.ITkMerger Merger, TkSharp.Merging.Models.TkFile[] Streams, TkSharp.Core.Models.ChangelogEntryType[] Types), TkSharp.Merging.Models.TkFile> Target);

namespace TkSharp.Merging;

public enum MergeResult
{
    Default,
    DelayWrite
}

public sealed class TkMerger
{
    private readonly ITkModWriter _output;
    private readonly ITkRom _rom;
    private readonly string[] _locales;
    private readonly TkResourceSizeCollector _resourceSizeCollector;
    private readonly SarcMerger _sarcMerger;
    private readonly PackMerger _packMerger;
    private readonly string? _ipsOutputFolderPath;
    private readonly TkPackFileCollector _packFileCollector;
    private readonly BfresMcMerger _bfresMcMerger;
    private readonly BntxMerger _bntxMerger;
    private readonly Dictionary<TkChangelog, Rstb> _resourceSizeOverrides = [];
    internal byte[]? MergedHeapDef;

    public TkMerger(ITkModWriter output, ITkRom rom, string[]? locales = null, string? ipsOutputFolderPath = null)
    {
        _output = output;
        _rom = rom;
        _locales = locales ?? ["USen"];
        _resourceSizeCollector = new TkResourceSizeCollector(output, rom);
        _sarcMerger = new SarcMerger(this, _resourceSizeCollector);
        _ipsOutputFolderPath = ipsOutputFolderPath;
        _packFileCollector = new TkPackFileCollector(this, _resourceSizeCollector, _rom);
        _packMerger = new PackMerger(_packFileCollector);
        _bfresMcMerger = new BfresMcMerger(rom);
        _bntxMerger = new BntxMerger(rom);
    }

    internal int GameVersion => _rom.GameVersion;

    public async ValueTask MergeAsync(IEnumerable<TkChangelog> changelogs, CancellationToken ct = default)
    {
        var tkChangelogs =
            changelogs as TkChangelog[] ?? changelogs.ToArray();

        LoadResourceSizeOverrides(tkChangelogs);

        Task[] tasks = [
            Task.Run(() => MergeIps(tkChangelogs), ct),
            Task.Run(() => MergeSubSdk(_output, tkChangelogs), ct),
            Task.Run(() => MergeCheats(_output, tkChangelogs), ct),
            Task.Run(() => MergeExeFs(_output, tkChangelogs), ct),
            Task.Run(() => MergeMals(tkChangelogs), ct),
            .. GetTargets(tkChangelogs)
                .Select(entry => Task.Run(() => MergeTarget(entry.Changelog, entry.Target), ct))
        ];

        await Task.WhenAll(tasks);

        await Task.Run(() => {
            _packFileCollector.Write();

            if (_packFileCollector.AiGlobalFileCount is { } aiGlobalFileCount) {
                TkAiHeapDefPatcher.Apply(this, _rom, aiGlobalFileCount);
            }

            _resourceSizeCollector.Write();
        }, ct);
    }

    public void Merge(IEnumerable<TkChangelog> changelogs)
    {
        var tkChangelogs =
            changelogs as TkChangelog[] ?? changelogs.ToArray();

        LoadResourceSizeOverrides(tkChangelogs);

        MergeIps(tkChangelogs);

        MergeSubSdk(_output, tkChangelogs);

        MergeCheats(_output, tkChangelogs);

        MergeExeFs(_output, tkChangelogs);

        MergeMals(tkChangelogs);

        foreach ((var entry, Either<(ITkMerger, TkFile[], ChangelogEntryType[]), TkFile> target) in GetTargets(tkChangelogs)) {
            MergeTarget(entry, target);
        }

        _packFileCollector.Write();

        if (_packFileCollector.AiGlobalFileCount is { } aiGlobalFileCount) {
            TkAiHeapDefPatcher.Apply(this, _rom, aiGlobalFileCount);
        }

        _resourceSizeCollector.Write();
    }

    private void MergeTarget(TkChangelogEntry changelog, Either<(ITkMerger, TkFile[], ChangelogEntryType[]), TkFile> target)
    {
        var relativeFilePath = changelog.RuntimeArchiveCanonicals.Count > 0
            ? _rom.CanonicalToRelativePath(changelog.Canonical, TkFileAttributes.None)
            : _rom.CanonicalToRelativePath(changelog.Canonical, changelog.Attributes);

        if (target.Case is (ITkMerger _, TkFile[] { Length: 0 }, _) or null) {
            if (_rom.GetVanilla(relativeFilePath, out var isFoundMissing) is { IsEmpty: false } vanilla) {
                CopyVanillaPlaceholderToOutput(vanilla, changelog);
                vanilla.Dispose();
                return;
            }

            TkLog.Instance.LogWarning(
                "Failed to copy placeholder file {FileName} because the vanilla file could not be found. {IsFoundMissing}",
                relativeFilePath, isFoundMissing
            );
            return;
        }

        using MemoryStream output = new();
        var result = MergeResult.Default;

        switch (target.Case) {
            case (ITkMerger merger, TkFile[] { Length: > 1 } files, ChangelogEntryType[] types): {
                // TODO: It would be more efficient to avoid
                // GetVanilla on nested files. Checking loaded
                // pack files first would be optimal. 
                using var vanilla = _rom.GetVanilla(relativeFilePath, out var isFoundMissing);

                if (vanilla.IsEmpty && merger is not BfresMcMerger) {
                    if (isFoundMissing && types.Any(static t => t is ChangelogEntryType.Changelog)) {
                        TkLog.Instance.LogWarning(
                            "The changelog for '{Canonical}' could not be merged because the vanilla file could not be found",
                            changelog.Canonical);
                        return;
                    }

                    changelog.RuntimeResourceSizeOverride = 0;
                    MergeCustomTarget(merger, files, types, changelog, output, _rom.GameVersion);
                    break;
                }

                var sources = files.Select(x => x.Source.OpenRead(x.FilePath)).ToArray();
                using var inputs = RentedBuffers<byte>.Allocate(sources, disposeStreams: true);
                if (merger is not BfresMcMerger) {
                    changelog.RuntimeResourceSizeOverride = 0;
                }

                result = merger.Merge(changelog, inputs, vanilla.Segment, output);
                break;
            }
            case (ITkMerger merger, TkFile[] { Length: 1 } streams, ChangelogEntryType[]): {
                using var vanilla = _rom.GetVanilla(relativeFilePath, out var isFoundMissing);
                var file = streams[0];

                if (vanilla.IsEmpty && merger is not BfresMcMerger) {
                    if (isFoundMissing && changelog.Type is ChangelogEntryType.Changelog) {
                        TkLog.Instance.LogWarning(
                            "The changelog for '{Canonical}' could not be merged because the vanilla file could not be found",
                            changelog.Canonical);
                        return;
                    }

                    CopyToOutput(file, relativeFilePath, changelog);
                    return;
                }

                using var src = file.Source.OpenRead(file.FilePath);
                using var input = RentedBuffer<byte>.Allocate(src);
                if (merger is not BfresMcMerger) {
                    changelog.RuntimeResourceSizeOverride = 0;
                }

                result = merger.MergeSingle(changelog, input.Segment, vanilla.Segment, output);
                break;
            }
            case TkFile copy:
                CopyToOutput(copy, relativeFilePath, changelog);
                return;
        }

        if (result is MergeResult.DelayWrite) {
            return;
        }

        CopyMergedToOutput(output, relativeFilePath, changelog);
    }

    public static void MergeCheats(ITkModWriter mergeOutput, IEnumerable<TkChangelog> changelogs)
    {
        var allCheats = changelogs
            .SelectMany(entry => entry.CheatFiles)
            .GroupBy(patch => patch.Name);

        foreach (var cheats in allCheats) {
            TkCheat merged = new(cheats.Key);
            foreach (var (key, bin) in cheats.SelectMany(x => x.Select(cheat => (cheat.Key, cheat.Value)))) {
                merged[key] = bin;
            }

            var outputFile = Path.Combine("cheats", $"{cheats.Key}.txt");

            try {
                using var output = mergeOutput.OpenWrite(outputFile);
                using StreamWriter writer = new(output);
                merged.WriteText(writer);
            }
            catch (Exception ex) {
                TkLog.Instance.LogError(ex, "Could not write cheats file");
            }
        }
    }

    public static void MergeSubSdk(ITkModWriter mergeOutput, IEnumerable<TkChangelog> changelogs)
    {
        const int maxSubSdkCount = 9;

        var totalWrittenFileCount = 0;
        var unwrittenOverflowFileCount = 0;

        System.Collections.Generic.HashSet<ulong> writtenHashes = [];

        foreach (var changelog in changelogs.Reverse()) {
            if (changelog.Source is null) {
                TkLog.Instance.LogError(
                    "Changelog '{Changelog}' has not been initialized. Try restarting to resolve the issue.",
                    changelog);
                continue;
            }

            foreach (var file in changelog.SubSdkFiles) {
                using var input = changelog.Source.OpenRead($"exefs/{file}");
                var data = new byte[input.Length];
                input.ReadExactly(data, 0, data.Length);

                if (!writtenHashes.Add(XxHash3.HashToUInt64(data))) {
                    continue;
                }

                if (totalWrittenFileCount >= maxSubSdkCount) {
                    unwrittenOverflowFileCount++;
                    continue;
                }

                using var output = mergeOutput.OpenWrite($"exefs/subsdk{++totalWrittenFileCount}");
                output.Write(data);
            }
        }

        if (unwrittenOverflowFileCount > 0) {
            TkLog.Instance.LogWarning(
                "{Count} SubSdk files were skipped when merging from the lowest priority mods.",
                unwrittenOverflowFileCount);
        }
    }

    public static void MergeExeFs(ITkModWriter mergeOutput, IEnumerable<TkChangelog> changelogs)
    {
        foreach (var changelog in changelogs) {
            if (changelog.Source is null) {
                TkLog.Instance.LogError(
                    "Changelog '{Changelog}' has not been initialized. Try restarting to resolve the issue.",
                    changelog);
                continue;
            }

            foreach (var inputOutput in changelog.ExeFiles.Select(exeFile => $"exefs/{exeFile}")) {
                using var input = changelog.Source.OpenRead(inputOutput);
                using var output = mergeOutput.OpenWrite(inputOutput);
                input.CopyTo(output);
            }
        }
    }

    private void MergeCustomTarget(ITkMerger merger, TkFile[] files, ChangelogEntryType[] types,
        TkChangelogEntry changelog, Stream output, int gameVersion)
    {
        var fakeVanillaFile = files[0];
        using var fakeVanillaSource = fakeVanillaFile.Source.OpenRead(fakeVanillaFile.FilePath);
        using var fakeVanilla = _rom.Zstd.Decompress(fakeVanillaSource);

        if (types[0] is not ChangelogEntryType.Copy
            || types.Skip(1).All(static t => t is not ChangelogEntryType.Changelog)) {
            MergeCustomTarget(merger, fakeVanilla.Segment, files.Skip(1), changelog, output, gameVersion);
            return;
        }

        List<ArraySegment<byte>> deltas = [];
        List<Stream> copyStreams = [];
        for (var i = 1; i < files.Length; i++) {
            var file = files[i];
            if (types[i] is ChangelogEntryType.Changelog) {
                using var stream = file.Source.OpenRead(file.FilePath);
                var buffer = new byte[stream.Length];
                stream.ReadExactly(buffer);
                deltas.Add(buffer);
            }
            else {
                copyStreams.Add(file.Source.OpenRead(file.FilePath));
            }
        }

        if (copyStreams.Count > 0) {
            using var targetsBuffer = RentedBuffers<byte>.Allocate(
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(copyStreams), disposeStreams: true);
            var synthesized = TkChangelogBuilder.CreateChangelogsExternal(
                changelog.Canonical, flags: default, fakeVanilla.Segment, targetsBuffer,
                changelog.Attributes, gameVersion);
            deltas.AddRange(synthesized);
        }

        if (deltas.Count == 0) {
            output.Write(fakeVanilla.Segment);
            return;
        }

        merger.Merge(changelog, deltas, fakeVanilla.Segment, output);
    }

    private static void MergeCustomTarget(ITkMerger merger, ArraySegment<byte> @base, IEnumerable<TkFile> targets, TkChangelogEntry changelog, Stream output, int gameVersion)
    {
        using var targetsBuffer = RentedBuffers<byte>.Allocate([.. targets.Select(x => x.Source.OpenRead(x.FilePath))], disposeStreams: true);
        var changelogs = TkChangelogBuilder.CreateChangelogsExternal(
            changelog.Canonical, flags: default, @base, targetsBuffer, changelog.Attributes, gameVersion
        );

        if (changelogs.Count == 0) {
            output.Write(@base);
            return;
        }

        merger.Merge(changelog, changelogs, @base, output);
    }

    private void CopyToOutput(TkFile file, string relativePath, TkChangelogEntry changelog)
    {
        var input = file.Source.OpenRead(file.FilePath);

        if (changelog.RuntimeArchiveCanonicals.Count != 0) {
            _packFileCollector.Collect(changelog, input);
            return;
        }

        using (input) {
            using var output = _output.OpenWrite(Path.Combine("romfs", relativePath));
    
            if (!TkResourceSizeCollector.RequiresDataForCalculation(relativePath)) {
                var decompressedSize = TkZstd.IsCompressed(input)
                    ? TkZstd.GetDecompressedSize(input)
                    : (int)input.Length;
                _resourceSizeCollector.Collect((int)input.Length, decompressedSize, relativePath, [], changelog.RuntimeResourceSizeOverride);
                input.CopyTo(output);
                return;
            }
    
            using var buffer = RentedBuffer<byte>.Allocate(input);
            var raw = buffer.Span;
    
            if (!TkZstd.IsCompressed(raw)) {
                _resourceSizeCollector.Collect(raw.Length, raw.Length, relativePath, raw, changelog.RuntimeResourceSizeOverride);
                output.Write(raw);
                return;
            }
    
            using var decompressed = SpanOwner<byte>.Allocate(TkZstd.GetDecompressedSize(raw));
            var data = decompressed.Span;
            _rom.Zstd.Decompress(raw, data);
            _resourceSizeCollector.Collect(raw.Length, data.Length, relativePath, data, changelog.RuntimeResourceSizeOverride);
            output.Write(raw);
        }
    }

    private void CopyVanillaPlaceholderToOutput(RentedBuffer<byte> input, TkChangelogEntry changelog)
    {
        if (changelog.RuntimeArchiveCanonicals.Count == 0) {
            throw new InvalidOperationException(
                "This should never have happened! Copying vanilla files into a mod is useless.");
        }

        _packFileCollector.Collect(changelog, input.Span.ToArray());
    }

    private void CopyMergedToOutput(in MemoryStream input, string relativePath, TkChangelogEntry changelog)
    {
        if (changelog.RuntimeArchiveCanonicals.Count != 0) {
            _packFileCollector.Collect(changelog, input);
            return;
        }

        CopyMergedToSimpleOutput(input, relativePath, changelog.Attributes, changelog.ZsDictionaryId,
            changelog.RuntimeResourceSizeOverride);
    }

    internal void CopyMergedToSimpleOutput(in MemoryStream input, string relativePath,
        TkFileAttributes entryFileAttributes, int zsDictionaryId, uint resourceSizeOverride = 0)
    {
        var buffer = input.GetSpan();

        if (TkAiHeapDefPatcher.IsHeapDefRelativePath(_rom, relativePath)) {
            MergedHeapDef = buffer.ToArray();
        }

        using var output = _output.OpenWrite(
            Path.Combine("romfs", relativePath));

        if (entryFileAttributes.HasFlag(TkFileAttributes.HasZsExtension)) {
            using var compressed = SpanOwner<byte>.Allocate(buffer.Count);
            var result = compressed.Span;
            var compressedSize = _rom.Zstd.Compress(buffer, result, zsDictionaryId);
            output.Write(result[..compressedSize]);
            _resourceSizeCollector.Collect(compressedSize, buffer.Count, relativePath, buffer, resourceSizeOverride);
            return;
        }

        _resourceSizeCollector.Collect(buffer.Count, buffer.Count, relativePath, buffer, resourceSizeOverride);
        output.Write(buffer);
    }

    private void MergeIps(TkChangelog[] changelogs)
    {
        var versionMatchedPatchFiles = changelogs
            .SelectMany(entry => entry.PatchFiles
                .Where(patch => patch.NsoBinaryId.Equals(_rom.NsoBinaryId, StringComparison.InvariantCultureIgnoreCase)));

        var merged = TkPatch.CreateWithDefaults(_rom.NsoBinaryId, shopParamLimit: 512);

        foreach (var patch in versionMatchedPatchFiles) {
            foreach (var (key, value) in patch.Entries) {
                merged.Entries[key] = value;
            }
        }

        var ipsFileName = $"{_rom.NsoBinaryId.ToUpper()}.ips";
        var outputFile = _ipsOutputFolderPath is not null
            ? Path.Combine(_ipsOutputFolderPath, ipsFileName)
            : Path.Combine("exefs", ipsFileName);

        using var output = _output.OpenWrite(outputFile);
        merged.WriteIps(output);
    }

    private void MergeMals(TkChangelog[] changelogs)
    {
        foreach (var locale in _locales) {
            var malsStreams = changelogs
                .SelectMals(locale)
                .Select(entry => entry.Changelog.Source!.OpenRead($"romfs/{entry.MalsFile}"))
                .ToList();

            using var combinedBuffers = RentedBuffers<byte>.Allocate(malsStreams.ToArray(), disposeStreams: true);

            if (combinedBuffers.Count == 0) {
                continue;
            }

            var canonical = $"Mals/{locale}.Product.sarc";
            const TkFileAttributes attributes = TkFileAttributes.HasZsExtension | TkFileAttributes.IsProductFile;
            TkChangelogEntry fakeEntry = new(canonical, ChangelogEntryType.Changelog, attributes, zsDictionaryId: 1);
            var relativeFilePath = _rom.CanonicalToRelativePath(canonical, attributes);

            using var vanilla = _rom.GetVanilla(relativeFilePath);
            if (vanilla.IsEmpty) {
                TkLog.Instance.LogWarning(
                    "The changelog for '{Canonical}' could not be merged because the vanilla file could not be found",
                    canonical);
                continue;
            }

            using MemoryStream ms = new();
            _sarcMerger.Merge(fakeEntry, combinedBuffers, vanilla.Segment, ms);

            CopyMergedToOutput(ms, relativeFilePath, fakeEntry);
        }
    }

    private IEnumerable<MergeTarget> GetTargets(TkChangelog[] changelogs)
    {
        return changelogs
            .SelectMany(changelog => changelog.ChangelogFiles
                .Where(entry => entry.Canonical is not TkResourceSizeOverride.CANONICAL)
                .Select(entry => (Entry: entry, Changelog: changelog))
            )
            .GroupBy(
                tuple => tuple.Entry,
                tuple => (tuple.Entry, tuple.Changelog)
            )
            .Select(GetInputs);
    }

    private MergeTarget GetInputs(IGrouping<TkChangelogEntry, (TkChangelogEntry Entry, TkChangelog Changelog)> group)
    {
        // Ensure the key changelog contains
        // every archive requesting this file
        group.Key.RuntimeArchiveCanonicals = group.SelectMany(x => x.Entry.ArchiveCanonicals).ToList();

        var last = group.LastOrDefault(x => x.Entry.Type != ChangelogEntryType.Placeholder);
        group.Key.RuntimeResourceSizeOverride = GetResourceSizeOverride(last.Entry, last.Changelog);

        if (GetMerger(group.Key.Canonical, group.Key.Attributes) is { } merger) {
            var entries = group
                .Where(changelog => changelog.Entry.Type != ChangelogEntryType.Placeholder)
                .ToArray();

            return (
                Changelog: group.Key,
                Target: (Merger: merger,
                    Streams: entries
                        .Select(changelog => new TkFile { FilePath = GetRelativeRomFsPath(changelog.Entry), Source = changelog.Changelog.Source! })
                        .ToArray(),
                    Types: entries.Select(changelog => changelog.Entry.Type).ToArray()
                )
            );
        }

        // TODO: Proper support for mixed version usage should
        //  be implemented, however by always using the path of
        //  the last entry, we can avoid explicitly handling it
        if (last.Entry is null || last.Changelog is null) {
            return (
                Changelog: group.Key,
                Target: Either<(ITkMerger Merger, TkFile[] Streams, ChangelogEntryType[] Types), TkFile>.Bottom
            );
        }

        return (
            Changelog: group.Key,
            Target: new TkFile { FilePath = GetRelativeRomFsPath(last.Entry), Source = last.Changelog.Source! }
        );
    }

    private uint GetResourceSizeOverride(TkChangelogEntry? entry, TkChangelog? changelog)
    {
        if (entry?.Type is not ChangelogEntryType.Copy
            || changelog is null
            || !_resourceSizeOverrides.TryGetValue(changelog, out var table)
            || !table.OverflowTable.TryGetValue(entry.Canonical, out var size)) {
            return 0;
        }

        return size;
    }

    private void LoadResourceSizeOverrides(IEnumerable<TkChangelog> changelogs)
    {
        _resourceSizeOverrides.Clear();

        foreach (var changelog in changelogs) {
            var entry = changelog.ChangelogFiles.FirstOrDefault(entry =>
                entry.Canonical is TkResourceSizeOverride.CANONICAL);
            if (entry is null || changelog.Source is null) {
                continue;
            }

            var relativePath = TkResourceSizeOverride.GetRelativePath(changelog.Source);
            if (!changelog.Source.Exists(relativePath)) {
                continue;
            }

            using var input = changelog.Source.OpenRead(relativePath);
            using var buffer = RentedBuffer<byte>.Allocate(input);
            _resourceSizeOverrides[changelog] = Rstb.FromBinary(buffer.Span);
        }
    }

    public ITkMerger? GetMerger(ReadOnlySpan<char> canonical, TkFileAttributes attributes = default)
    {
        return canonical switch {
            "GameData/GameDataList.Product.byml" => GameDataMerger.Instance,
            "RSDB/Tag.Product.rstbl.byml" => RsdbTagMerger.Instance,
            "RSDB/GameSafetySetting.Product.rstbl.byml" => RsdbRowMergers.NameHash,
            "RSDB/RumbleCall.Product.rstbl.byml" or "RSDB/UIScreen.Product.rstbl.byml" => RsdbRowMergers.Name,
            "RSDB/TagDef.Product.rstbl.byml" => RsdbRowMergers.FullTagId,
            "RSDB/ActorInfo.Product.rstbl.byml" or
                "RSDB/AttachmentActorInfo.Product.rstbl.byml" or
                "RSDB/Challenge.Product.rstbl.byml" or
                "RSDB/EnhancementMaterialInfo.Product.rstbl.byml" or
                "RSDB/EventPlayEnvSetting.Product.rstbl.byml" or
                "RSDB/EventSetting.Product.rstbl.byml" or
                "RSDB/GameActorInfo.Product.rstbl.byml" or
                "RSDB/GameAnalyzedEventInfo.Product.rstbl.byml" or
                "RSDB/GameEventBaseSetting.Product.rstbl.byml" or
                "RSDB/GameEventMetadata.Product.rstbl.byml" or
                "RSDB/LoadingTips.Product.rstbl.byml" or
                "RSDB/Location.Product.rstbl.byml" or
                "RSDB/LocatorData.Product.rstbl.byml" or
                "RSDB/PouchActorInfo.Product.rstbl.byml" or
                "RSDB/XLinkPropertyTable.Product.rstbl.byml" or
                "RSDB/XLinkPropertyTableList.Product.rstbl.byml" => RsdbRowMergers.RowId,
            _ => Path.GetExtension(canonical) switch {
                ".pack" => _packMerger,
                ".bfarc" or ".bkres" or ".blarc" or ".genvb" or ".sarc" or ".ta" => _sarcMerger,
                ".bntx" => canonical.EndsWith("__Combined.bntx") ? _bntxMerger : null,
                ".byml" or ".bgyml" => BymlMerger.Instance,
                ".asb" => AsbMerger.Instance,
                ".baev" => BaevMerger.Instance,
                ".msbt" => MsbtMerger.Instance,
                ".bfres" => attributes.HasFlag(TkFileAttributes.HasMcExtension) ? _bfresMcMerger : null,
                _ => null
            }
        };
    }

    private string GetRelativeRomFsPath(TkChangelogEntry entry)
    {
        ReadOnlySpan<char> canon = entry.Canonical;

        if (entry.Versions.Count == 0) {
            return Path.Combine("romfs", entry.Canonical);
        }

        // ReSharper disable once ConvertIfStatementToSwitchStatement
        if (canon.Length > 15 && canon[..15] is "Event/EventFlow") {
            var eventName = Path.GetFileNameWithoutExtension(canon);
            var targetVersion = _rom.EventFlowVersions.TryGetValue(eventName, out var version)
                ? GetBestVersion(int.Parse(version), entry.Versions)
                : entry.Versions[0];
            return Path.Combine("romfs", $"{entry.Canonical}{targetVersion}");
        }

        if (canon.Length > 8 && canon[..8] is "Sequence") {
            var sequenceName = Path.GetFileNameWithoutExtension(canon);
            var targetVersion = _rom.SequenceVersions.TryGetValue(sequenceName, out var version)
                ? GetBestVersion(int.Parse(version.AsSpan()[^3..]), entry.Versions)
                : entry.Versions[0];
            return Path.Combine("romfs", $"{entry.Canonical}{targetVersion}");
        }

        if (canon.Length > 6 && canon[..6] is "Effect") {
            var effectName = Path.GetFileNameWithoutExtension(canon);
            var targetVersion = _rom.EffectVersions.TryGetValue(effectName, out var version)
                ? GetBestVersion(int.Parse(version.AsSpan()[^3..]), entry.Versions)
                : entry.Versions[0];
            return Path.Combine("romfs", $"{entry.Canonical}{targetVersion}");
        }

        if (canon.Length > 5 && canon[..5] is "Logic") {
            var logicName = Path.GetFileNameWithoutExtension(canon);
            var targetVersion = _rom.LogicVersions.TryGetValue(logicName, out var version)
                ? GetBestVersion(int.Parse(version.AsSpan()[^3..]), entry.Versions)
                : entry.Versions[0];
            return Path.Combine("romfs", $"{entry.Canonical}{targetVersion}");
        }

        if (canon.Length > 2 && canon[..2] is "AI") {
            var aiName = Path.GetFileNameWithoutExtension(canon);
            var targetVersion = _rom.AiVersions.TryGetValue(aiName, out var version)
                ? GetBestVersion(int.Parse(version.AsSpan()[^3..]), entry.Versions)
                : entry.Versions[0];
            return Path.Combine("romfs", $"{entry.Canonical}{targetVersion}");
        }

        return Path.Combine("romfs", $"{entry.Canonical}{GetBestVersion(_rom.GameVersion, entry.Versions)}");
    }

    private static int GetBestVersion(int target, List<int> provided)
    {
        return provided.LastOrDefault(version => target >= version, provided[0]);
    }
}