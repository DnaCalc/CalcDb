using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CalcDb.Storage;

/// <summary>
/// Declared fault and ordering assumptions for <see cref="CrashCutExporter"/> (II-08 §23, T-TXN-24, T-TXN-38).
/// </summary>
public sealed record CrashCutModel
{
    public static CrashCutModel Default { get; } = new();

    public string ModelName { get; init; } = "WholePageIndependent";

    public bool EnumerateSubmissionPrefixes { get; init; } = true;

    public bool AllowWholePageReordering { get; init; } = true;

    public bool IncludeTornSectorCuts { get; init; }

    public int SectorSize { get; init; } = 512;

    /// <summary>Explicit intra-effect byte tear offsets; null defaults to multiples of <see cref="SectorSize"/>.</summary>
    public IReadOnlyList<int>? TearOffsets { get; init; }

    public bool RespectFlushBarriers { get; init; } = true;

    public int MaxReorderedCuts { get; init; } = 4096;

    public string FlushAssumption { get; init; } =
        "Unflushed buffered transfers carry no power-loss survival guarantee; FlushFileBuffers narrows preceding effects only under the declared adapter contract.";

    public string TearingAssumption { get; init; } =
        "Whole-page cuts omit intra-page tearing; torn cuts split transfers at declared byte offsets without claiming an observed ACE outcome.";

    /// <summary>A modeled cut is never an observed ACE outcome (II-08 §23, T-TXN-38, T-TXN-39).</summary>
    public bool IsObservedAceOutcome => false;
}

/// <summary>
/// Coordinator/session context carried on every enumerated cut state key even when file hashes match (T-TXN-39).
/// </summary>
public sealed record CrashCutContext
{
    public static CrashCutContext Empty { get; } = new();

    public ulong WorkspaceIncarnation { get; init; }

    public ulong PublicationGeneration { get; init; }

    public IReadOnlyList<ulong> ActiveLockerIds { get; init; } = [];

    public bool ForceFlushRequested { get; init; }

    public bool ReturnPrepared { get; init; }

    public bool AdapterHandoff { get; init; }

    public bool CallerObservedReturn { get; init; }

    public string SourceOwnershipNote { get; init; } = "CallerRetained";

    public string OperationLabel { get; init; } = "Commit";

    public bool IsLiveRollback { get; init; }
}

/// <summary>
/// Full simulator state key retained per cut (II-08 §23, T-TXN-39). Equal <see cref="ImageSha256"/> values never
/// collapse distinct pending effects, completed flushes, locker ownership, or return acknowledgements.
/// </summary>
public sealed record CrashCutStateKey
{
    public required string PolicyName { get; init; }

    public required string ModelName { get; init; }

    public required string OperationLabel { get; init; }

    public required string CutKind { get; init; }

    public required bool IsLiveRollback { get; init; }

    public required int ProgramStep { get; init; }

    public required IReadOnlyList<int> AppliedSteps { get; init; }

    public IReadOnlyDictionary<int, int>? PartialStepBytes { get; init; }

    public required IReadOnlyList<int> PendingSteps { get; init; }

    public required IReadOnlyList<int> CompletedFlushes { get; init; }

    public required IReadOnlyList<ulong> ActiveLockerIds { get; init; }

    public required ulong WorkspaceIncarnation { get; init; }

    public required ulong PublicationGeneration { get; init; }

    public required bool ForceFlushRequested { get; init; }

    public required bool ReturnPrepared { get; init; }

    public required bool AdapterHandoff { get; init; }

    public required bool CallerObservedReturn { get; init; }

    public required string SourceOwnershipNote { get; init; }

    public required string ImageSha256 { get; init; }
}

public sealed record CrashCut
{
    public required string CutId { get; init; }

    public required string ImageSha256 { get; init; }

    public required byte[] Image { get; init; }

    public required CrashCutStateKey StateKey { get; init; }

    public required string FlushAssumption { get; init; }

    public required string TearingAssumption { get; init; }

    public bool IsObservedAceOutcome => false;

    public bool HasUndefinedExtendedBytes { get; init; }

    public IReadOnlyList<ByteRange> UndefinedRanges { get; init; } = [];
}

/// <summary>
/// One deduplicated cut image paired with every <see cref="CrashCutStateKey"/> that produced it (II-08 §23, T-TXN-39).
/// </summary>
public sealed record ExportedCutArtifact
{
    public required string ImageSha256 { get; init; }

    public required int ByteLength { get; init; }

    public required byte[] Image { get; init; }

    public required IReadOnlyList<CrashCutStateKey> StateKeys { get; init; }
}

public sealed record CrashCutEnumeration
{
    public required CrashCutModel Model { get; init; }

    public required IReadOnlyList<CrashCut> Cuts { get; init; }

    public required IReadOnlyList<ExportedCutArtifact> DistinctArtifacts { get; init; }

    public required long TotalTransferBytes { get; init; }

    public bool ReorderingTruncated { get; init; }
}

/// <summary>One portable file artifact produced by <see cref="CrashCutExporter.BuildExportBundle"/> (RQ-PORT-01, T-TXN-39).</summary>
public sealed record CrashCutExportFile(string FileName, ReadOnlyMemory<byte> Image);

/// <summary>Pure portable crash-cut export bundle containing serialized JSON manifest and deduplicated cut images (RQ-PORT-01, T-TXN-39).</summary>
public sealed record CrashCutExportBundle(
    string ManifestFileName,
    string ManifestJson,
    IReadOnlyList<CrashCutExportFile> ImageFiles,
    int DistinctImageCount,
    int TotalStateCount);

/// <summary>
/// Enumerates and exports crash-cut images and state metadata from compiled <see cref="NativeProgram"/> instances for
/// independent opener verification (II-08 §23; T-TXN-23, T-TXN-24, T-TXN-38, T-TXN-39, T-ISAM-41).
/// </summary>
public static class CrashCutExporter
{
    private static readonly JsonSerializerOptions s_jsonOptions = new() { WriteIndented = true };

    public static CrashCutEnumeration Enumerate(
        ReadOnlyMemory<byte> baseImage,
        NativeProgram program,
        CrashCutModel? model = null,
        CrashCutContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        model ??= CrashCutModel.Default;
        context ??= CrashCutContext.Empty;

        List<CrashCut> cuts = [];
        bool truncated = false;
        EnumerateSingleProgram(baseImage, program, model, context, cuts, ref truncated);
        return BuildEnumeration(model, cuts, TotalBytes(program), truncated);
    }

    /// <summary>
    /// Compile and enumerate all requested policy branches (for example CRASH-ORDER-DATA, CRASH-ORDER-INDEX, and
    /// CRASH-ORDER-REPEAT fallbacks) over one <see cref="PreparedUnit"/> (T-TXN-23, T-TXN-38).
    /// </summary>
    public static CrashCutEnumeration EnumerateBranches(
        ReadOnlyMemory<byte> baseImage,
        PreparedUnit unit,
        IReadOnlyList<ProgramPolicy> policies,
        ulong fileIncarnation,
        CrashCutModel? model = null,
        CrashCutContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(policies);
        model ??= CrashCutModel.Default;
        context ??= CrashCutContext.Empty;

        List<CrashCut> cuts = [];
        long maxTransferBytes = 0;
        bool truncated = false;
        foreach (ProgramPolicy policy in policies)
        {
            ProgramCompilation compiled = NativeProgram.Compile(unit, policy, fileIncarnation, (ulong)baseImage.Length);
            if (!compiled.Succeeded || compiled.Program is not { } program)
            {
                throw new InvalidOperationException($"Cannot enumerate branch '{policy.Name}': {compiled.Failure}");
            }
            maxTransferBytes = Math.Max(maxTransferBytes, TotalBytes(program));
            EnumerateSingleProgram(baseImage, program, model, context, cuts, ref truncated);
        }
        return BuildEnumeration(model, cuts, maxTransferBytes, truncated);
    }

    /// <summary>
    /// Enumerate crash cuts of a compiled <paramref name="rollbackProgram"/> starting from the interrupted file image
    /// left after step <paramref name="interruptedAfterStepCount"/> of <paramref name="forwardProgram"/> (II-08 §20, §23).
    /// </summary>
    public static CrashCutEnumeration EnumerateLiveRollback(
        ReadOnlyMemory<byte> baseImage,
        NativeProgram forwardProgram,
        int interruptedAfterStepCount,
        NativeProgram rollbackProgram,
        CrashCutModel? model = null,
        CrashCutContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(forwardProgram);
        ArgumentNullException.ThrowIfNull(rollbackProgram);
        if (interruptedAfterStepCount < 0 || interruptedAfterStepCount > forwardProgram.Effects.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(interruptedAfterStepCount));
        }

        model ??= CrashCutModel.Default;
        context ??= CrashCutContext.Empty;

        byte[] interrupted = baseImage.ToArray();
        List<ByteRange> undefinedRanges = [];
        for (int i = 0; i < interruptedAfterStepCount; i++)
        {
            ApplyEffect(ref interrupted, forwardProgram.Effects[i], null, undefinedRanges);
        }

        CrashCutContext rollbackContext = context with
        {
            IsLiveRollback = true,
            OperationLabel = $"{context.OperationLabel}/LiveRollback@{interruptedAfterStepCount}",
        };

        List<CrashCut> cuts = [];
        bool truncated = false;
        EnumerateSingleProgram(interrupted, rollbackProgram, model, rollbackContext, cuts, ref truncated, undefinedRanges);
        return BuildEnumeration(model, cuts, TotalBytes(rollbackProgram), truncated);
    }

    /// <summary>
    /// Build a pure portable export bundle containing every distinct cut image once (keyed by SHA-256) and a JSON
    /// manifest retaining all state keys and declared model assumptions without performing OS filesystem I/O
    /// (RQ-PORT-01, T-TXN-39, T-ISAM-41).
    /// </summary>
    public static CrashCutExportBundle BuildExportBundle(CrashCutEnumeration enumeration, string fileExtension = ".accdb")
    {
        ArgumentNullException.ThrowIfNull(enumeration);
        ArgumentNullException.ThrowIfNull(fileExtension);

        List<CrashCutExportFile> imageFiles = new(enumeration.DistinctArtifacts.Count);
        foreach (ExportedCutArtifact artifact in enumeration.DistinctArtifacts)
        {
            string fileName = artifact.ImageSha256 + fileExtension;
            imageFiles.Add(new CrashCutExportFile(fileName, artifact.Image));
        }

        var manifestPayload = new
        {
            model = enumeration.Model,
            totalTransferBytes = enumeration.TotalTransferBytes,
            reorderingTruncated = enumeration.ReorderingTruncated,
            distinctImageCount = enumeration.DistinctArtifacts.Count,
            totalStateCount = enumeration.Cuts.Count,
            artifacts = enumeration.DistinctArtifacts.Select(a => new
            {
                imageSha256 = a.ImageSha256,
                byteLength = a.ByteLength,
                fileName = a.ImageSha256 + fileExtension,
                stateKeys = a.StateKeys,
            }),
            cuts = enumeration.Cuts.Select(c => new
            {
                cutId = c.CutId,
                imageSha256 = c.ImageSha256,
                isObservedAceOutcome = c.IsObservedAceOutcome,
                hasUndefinedExtendedBytes = c.HasUndefinedExtendedBytes,
                undefinedRanges = c.UndefinedRanges,
                flushAssumption = c.FlushAssumption,
                tearingAssumption = c.TearingAssumption,
                stateKey = c.StateKey,
            }),
        };

        string manifestJson = JsonSerializer.Serialize(manifestPayload, s_jsonOptions);
        return new CrashCutExportBundle("manifest.json", manifestJson, imageFiles, enumeration.DistinctArtifacts.Count, enumeration.Cuts.Count);
    }

    /// <summary>
    /// Materialize a <see cref="CrashCutEnumeration"/> through a host-supplied <paramref name="writeFile"/> sink
    /// (invoked once per distinct cut image file name and once for <c>manifest.json</c>) with zero direct OS
    /// filesystem calls inside <c>CalcDb.Storage</c> (RQ-PORT-01, T-TXN-39, T-ISAM-41).
    /// </summary>
    public static CrashCutExportBundle Export(
        CrashCutEnumeration enumeration,
        Action<string, ReadOnlyMemory<byte>> writeFile,
        string fileExtension = ".accdb")
    {
        ArgumentNullException.ThrowIfNull(writeFile);
        CrashCutExportBundle bundle = BuildExportBundle(enumeration, fileExtension);
        foreach (CrashCutExportFile imageFile in bundle.ImageFiles)
        {
            writeFile(imageFile.FileName, imageFile.Image);
        }
        writeFile(bundle.ManifestFileName, Encoding.UTF8.GetBytes(bundle.ManifestJson));
        return bundle;
    }

    private static void EnumerateSingleProgram(
        ReadOnlyMemory<byte> baseImage,
        NativeProgram program,
        CrashCutModel model,
        CrashCutContext context,
        List<CrashCut> cuts,
        ref bool truncated,
        IReadOnlyList<ByteRange>? initialUndefined = null)
    {
        int totalSteps = program.Effects.Count;
        bool hasFlush = program.Effects.Any(e => e.Kind == EffectKind.Flush);
        bool forceRequested = context.ForceFlushRequested || program.Policy.FinalFlush;
        string cutBaseKind = context.IsLiveRollback ? "LiveRollback" : "SubmissionPrefix";

        if (model.EnumerateSubmissionPrefixes)
        {
            for (int prefix = 0; prefix <= totalSteps; prefix++)
            {
                byte[] image = baseImage.ToArray();
                List<int> applied = [];
                List<int> flushes = [];
                List<ByteRange> undefined = initialUndefined is { Count: > 0 } ? [.. initialUndefined] : [];
                for (int i = 0; i < prefix; i++)
                {
                    NativeEffect effect = program.Effects[i];
                    ApplyEffect(ref image, effect, null, undefined);
                    applied.Add(i);
                    if (effect.Kind == EffectKind.Flush)
                    {
                        flushes.Add(i);
                    }
                }
                List<int> pending = Enumerable.Range(prefix, totalSteps - prefix).ToList();
                bool atEnd = prefix == totalSteps;
                cuts.Add(CreateCut(
                    cuts.Count,
                    image,
                    program,
                    model,
                    context,
                    cutBaseKind,
                    prefix,
                    applied,
                    partial: null,
                    pending,
                    flushes,
                    forceRequested,
                    atEnd && context.ReturnPrepared,
                    atEnd && context.AdapterHandoff,
                    atEnd && context.CallerObservedReturn,
                    undefined));

                if (model.IncludeTornSectorCuts && prefix < totalSteps)
                {
                    NativeEffect next = program.Effects[prefix];
                    if (next.Kind == EffectKind.Transfer)
                    {
                        foreach (int tearLen in EnumerateTearLengths((int)next.FileRange.Length, model))
                        {
                            byte[] tornImage = image.ToArray();
                            List<ByteRange> tornUndefined = [.. undefined];
                            ApplyEffect(ref tornImage, next, tearLen, tornUndefined);
                            var partialMap = new Dictionary<int, int> { [prefix] = tearLen };
                            List<int> tornPending = Enumerable.Range(prefix + 1, totalSteps - prefix - 1).ToList();
                            cuts.Add(CreateCut(
                                cuts.Count,
                                tornImage,
                                program,
                                model,
                                context,
                                "PartialTorn",
                                prefix,
                                [.. applied],
                                partialMap,
                                tornPending,
                                [.. flushes],
                                forceRequested,
                                returnPrepared: false,
                                adapterHandoff: false,
                                callerObservedReturn: false,
                                tornUndefined));
                        }
                    }
                }
            }
        }

        if (model.AllowWholePageReordering && totalSteps > 0)
        {
            EnumerateWholePageEpochCuts(baseImage, program, model, context, forceRequested, cuts, ref truncated, initialUndefined);
        }
        else if (!model.EnumerateSubmissionPrefixes && totalSteps == 0 && !hasFlush)
        {
            byte[] image = baseImage.ToArray();
            List<ByteRange> undefined = initialUndefined is { Count: > 0 } ? [.. initialUndefined] : [];
            cuts.Add(CreateCut(
                cuts.Count,
                image,
                program,
                model,
                context,
                context.IsLiveRollback ? "LiveRollback" : "WholePagePair",
                0,
                [],
                null,
                [],
                [],
                forceRequested,
                context.ReturnPrepared,
                context.AdapterHandoff,
                context.CallerObservedReturn,
                undefined));
        }
    }

    private static void EnumerateWholePageEpochCuts(
        ReadOnlyMemory<byte> baseImage,
        NativeProgram program,
        CrashCutModel model,
        CrashCutContext context,
        bool forceRequested,
        List<CrashCut> cuts,
        ref bool truncated,
        IReadOnlyList<ByteRange>? initialUndefined)
    {
        IReadOnlyList<NativeEffect> effects = program.Effects;
        List<int> flushSteps = [];
        if (model.RespectFlushBarriers)
        {
            for (int i = 0; i < effects.Count; i++)
            {
                if (effects[i].Kind == EffectKind.Flush)
                {
                    flushSteps.Add(i);
                }
            }
        }

        // Partition into epochs bounded by flush barriers: an epoch after flush F assumes F and all steps <= F completed.
        int start = 0;
        for (int epochIndex = 0; epochIndex <= flushSteps.Count; epochIndex++)
        {
            int end = epochIndex < flushSteps.Count ? flushSteps[epochIndex] : effects.Count;
            List<int> forcedPrefix = [];
            List<int> flushesBefore = [];
            for (int i = 0; i < start; i++)
            {
                forcedPrefix.Add(i);
                if (effects[i].Kind == EffectKind.Flush)
                {
                    flushesBefore.Add(i);
                }
            }

            List<int> epochNonFlush = [];
            for (int i = start; i < end; i++)
            {
                if (effects[i].Kind != EffectKind.Flush)
                {
                    epochNonFlush.Add(i);
                }
            }

            if (epochNonFlush.Count > 0)
            {
                // Group transfers in this epoch by PageNumber (maintaining per-page chain order); each ResizeExtent is its own unit.
                List<List<int>> units = [];
                Dictionary<ulong, List<int>> byPage = [];
                foreach (int step in epochNonFlush)
                {
                    NativeEffect e = effects[step];
                    if (e.Kind == EffectKind.ResizeExtent)
                    {
                        units.Add([step]);
                    }
                    else if (e.Kind == EffectKind.Transfer && e.PageNumber is { } page)
                    {
                        if (!byPage.TryGetValue(page, out List<int>? list))
                        {
                            byPage[page] = list = [];
                            units.Add(list);
                        }
                        list.Add(step);
                    }
                }

                // Enumerate per-unit prefix lengths (0..unit.Count), filtering by Predecessors inside this epoch.
                int[] counts = new int[units.Count];
                EnumerateUnitCombinations(
                    0,
                    units,
                    counts,
                    forcedPrefix,
                    flushesBefore,
                    baseImage,
                    program,
                    model,
                    context,
                    forceRequested,
                    cuts,
                    ref truncated,
                    initialUndefined);
            }
            else if (epochIndex > 0)
            {
                // Post-flush terminal state (e.g., FinalFlush completed with no transfers after it)
                byte[] image = baseImage.ToArray();
                List<ByteRange> undefined = initialUndefined is { Count: > 0 } ? [.. initialUndefined] : [];
                foreach (int step in forcedPrefix)
                {
                    ApplyEffect(ref image, effects[step], null, undefined);
                }
                List<int> pending = Enumerable.Range(start, effects.Count - start).ToList();
                bool atEnd = start == effects.Count;
                cuts.Add(CreateCut(
                    cuts.Count,
                    image,
                    program,
                    model,
                    context,
                    context.IsLiveRollback ? "LiveRollback" : "WholePagePair",
                    start,
                    forcedPrefix,
                    null,
                    pending,
                    flushesBefore,
                    forceRequested,
                    atEnd && context.ReturnPrepared,
                    atEnd && context.AdapterHandoff,
                    atEnd && context.CallerObservedReturn,
                    undefined));
            }

            if (epochIndex < flushSteps.Count)
            {
                start = flushSteps[epochIndex] + 1;
            }
        }
    }

    private static void EnumerateUnitCombinations(
        int unitIndex,
        List<List<int>> units,
        int[] counts,
        List<int> forcedPrefix,
        List<int> flushesBefore,
        ReadOnlyMemory<byte> baseImage,
        NativeProgram program,
        CrashCutModel model,
        CrashCutContext context,
        bool forceRequested,
        List<CrashCut> cuts,
        ref bool truncated,
        IReadOnlyList<ByteRange>? initialUndefined)
    {
        if (truncated)
        {
            return;
        }
        if (unitIndex == units.Count)
        {
            HashSet<int> appliedSet = [.. forcedPrefix];
            for (int u = 0; u < units.Count; u++)
            {
                for (int k = 0; k < counts[u]; k++)
                {
                    appliedSet.Add(units[u][k]);
                }
            }

            // Every applied step must have all its Predecessors also applied.
            foreach (int step in appliedSet)
            {
                foreach (int pred in program.Effects[step].Predecessors)
                {
                    if (!appliedSet.Contains(pred))
                    {
                        return;
                    }
                }
            }

            List<int> applied = [.. appliedSet.Order()];
            List<int> pending = [];
            for (int s = 0; s < program.Effects.Count; s++)
            {
                if (!appliedSet.Contains(s))
                {
                    pending.Add(s);
                }
            }

            byte[] image = baseImage.ToArray();
            List<ByteRange> undefined = initialUndefined is { Count: > 0 } ? [.. initialUndefined] : [];
            foreach (int step in applied)
            {
                ApplyEffect(ref image, program.Effects[step], null, undefined);
            }

            if (cuts.Count >= model.MaxReorderedCuts)
            {
                truncated = true;
                return;
            }

            bool allApplied = pending.Count == 0;
            cuts.Add(CreateCut(
                cuts.Count,
                image,
                program,
                model,
                context,
                context.IsLiveRollback ? "LiveRollback" : "WholePagePair",
                applied.Count > 0 ? applied[^1] + 1 : 0,
                applied,
                null,
                pending,
                [.. flushesBefore],
                forceRequested,
                allApplied && context.ReturnPrepared,
                allApplied && context.AdapterHandoff,
                allApplied && context.CallerObservedReturn,
                undefined));
            return;
        }

        int max = units[unitIndex].Count;
        for (int c = 0; c <= max; c++)
        {
            counts[unitIndex] = c;
            EnumerateUnitCombinations(unitIndex + 1, units, counts, forcedPrefix, flushesBefore, baseImage, program, model, context, forceRequested, cuts, ref truncated, initialUndefined);
            if (truncated)
            {
                return;
            }
        }
    }

    private static IEnumerable<int> EnumerateTearLengths(int totalLength, CrashCutModel model)
    {
        if (totalLength <= 1)
        {
            yield break;
        }
        if (model.TearOffsets is { Count: > 0 } offsets)
        {
            foreach (int o in offsets.Distinct().Order())
            {
                if (o > 0 && o < totalLength)
                {
                    yield return o;
                }
            }
            yield break;
        }
        int step = Math.Max(1, model.SectorSize);
        for (int o = step; o < totalLength; o += step)
        {
            yield return o;
        }
    }

    private static void ApplyEffect(ref byte[] image, NativeEffect effect, int? maxTransferBytes, List<ByteRange> undefinedRanges)
    {
        switch (effect.Kind)
        {
            case EffectKind.Flush:
                break;
            case EffectKind.ResizeExtent:
                if (effect.NewExtent > (ulong)image.Length)
                {
                    ulong oldLen = (ulong)image.Length;
                    Array.Resize(ref image, (int)effect.NewExtent);
                    if (effect.Growth == ExtentGrowth.WriteLastByte && image.Length > 0)
                    {
                        image[^1] = 0x00;
                        if (effect.NewExtent - 1 > oldLen)
                        {
                            undefinedRanges.Add(new ByteRange(oldLen, effect.NewExtent - 1));
                        }
                    }
                    else
                    {
                        undefinedRanges.Add(new ByteRange(oldLen, effect.NewExtent));
                    }
                }
                else if (effect.NewExtent < (ulong)image.Length)
                {
                    Array.Resize(ref image, (int)effect.NewExtent);
                    for (int ui = undefinedRanges.Count - 1; ui >= 0; ui--)
                    {
                        ByteRange ur = undefinedRanges[ui];
                        if (ur.Start >= effect.NewExtent)
                        {
                            undefinedRanges.RemoveAt(ui);
                        }
                        else if (ur.End > effect.NewExtent)
                        {
                            undefinedRanges[ui] = new ByteRange(ur.Start, effect.NewExtent);
                        }
                    }
                }
                break;
            case EffectKind.Transfer:
                int count = maxTransferBytes is { } cap ? Math.Min(cap, effect.Source.Length) : effect.Source.Length;
                int start = (int)effect.FileRange.Start;
                if (start + count > image.Length)
                {
                    Array.Resize(ref image, start + count);
                }
                effect.Source.Span[..count].CopyTo(image.AsSpan(start, count));
                if (count > 0 && undefinedRanges.Count > 0)
                {
                    ulong covStart = (ulong)start;
                    ulong covEnd = covStart + (ulong)count;
                    for (int ui = undefinedRanges.Count - 1; ui >= 0; ui--)
                    {
                        ByteRange ur = undefinedRanges[ui];
                        if (covEnd <= ur.Start || covStart >= ur.End)
                        {
                            continue;
                        }
                        undefinedRanges.RemoveAt(ui);
                        if (covStart > ur.Start)
                        {
                            undefinedRanges.Insert(ui, new ByteRange(ur.Start, covStart));
                            if (covEnd < ur.End)
                            {
                                undefinedRanges.Insert(ui + 1, new ByteRange(covEnd, ur.End));
                            }
                        }
                        else if (covEnd < ur.End)
                        {
                            undefinedRanges.Insert(ui, new ByteRange(covEnd, ur.End));
                        }
                    }
                }
                break;
        }
    }

    private static CrashCut CreateCut(
        int index,
        byte[] image,
        NativeProgram program,
        CrashCutModel model,
        CrashCutContext context,
        string cutKind,
        int programStep,
        IReadOnlyList<int> applied,
        IReadOnlyDictionary<int, int>? partial,
        IReadOnlyList<int> pending,
        IReadOnlyList<int> flushes,
        bool forceRequested,
        bool returnPrepared,
        bool adapterHandoff,
        bool callerObservedReturn,
        List<ByteRange> undefined)
    {
        string sha = Convert.ToHexStringLower(SHA256.HashData(image));
        var key = new CrashCutStateKey
        {
            PolicyName = program.Policy.Name,
            ModelName = model.ModelName,
            OperationLabel = context.OperationLabel,
            CutKind = cutKind,
            IsLiveRollback = context.IsLiveRollback,
            ProgramStep = programStep,
            AppliedSteps = applied,
            PartialStepBytes = partial,
            PendingSteps = pending,
            CompletedFlushes = flushes,
            ActiveLockerIds = context.ActiveLockerIds,
            WorkspaceIncarnation = context.WorkspaceIncarnation,
            PublicationGeneration = context.PublicationGeneration,
            ForceFlushRequested = forceRequested,
            ReturnPrepared = returnPrepared,
            AdapterHandoff = adapterHandoff,
            CallerObservedReturn = callerObservedReturn,
            SourceOwnershipNote = context.SourceOwnershipNote,
            ImageSha256 = sha,
        };
        return new CrashCut
        {
            CutId = $"cut-{index:D4}-{sha[..8]}",
            ImageSha256 = sha,
            Image = image,
            StateKey = key,
            FlushAssumption = model.FlushAssumption,
            TearingAssumption = model.TearingAssumption,
            HasUndefinedExtendedBytes = undefined.Count > 0,
            UndefinedRanges = undefined,
        };
    }

    private static CrashCutEnumeration BuildEnumeration(CrashCutModel model, List<CrashCut> cuts, long totalTransferBytes, bool truncated)
    {
        Dictionary<string, (byte[] Image, List<CrashCutStateKey> Keys)> byHash = new(StringComparer.Ordinal);
        foreach (CrashCut cut in cuts)
        {
            if (!byHash.TryGetValue(cut.ImageSha256, out (byte[] Image, List<CrashCutStateKey> Keys) bucket))
            {
                bucket = (cut.Image, []);
                byHash[cut.ImageSha256] = bucket;
            }
            bucket.Keys.Add(cut.StateKey);
        }

        List<ExportedCutArtifact> artifacts = [];
        foreach ((string sha, (byte[] image, List<CrashCutStateKey> keys)) in byHash.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            artifacts.Add(new ExportedCutArtifact
            {
                ImageSha256 = sha,
                ByteLength = image.Length,
                Image = image,
                StateKeys = keys,
            });
        }

        return new CrashCutEnumeration
        {
            Model = model,
            Cuts = cuts,
            DistinctArtifacts = artifacts,
            TotalTransferBytes = totalTransferBytes,
            ReorderingTruncated = truncated,
        };
    }

    private static long TotalBytes(NativeProgram program)
    {
        long total = 0;
        foreach (NativeEffect e in program.Effects)
        {
            if (e.Kind == EffectKind.Transfer)
            {
                total += (long)e.FileRange.Length;
            }
        }
        return total;
    }
}
