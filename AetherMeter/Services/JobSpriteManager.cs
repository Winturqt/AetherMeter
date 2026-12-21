using System;
using System.Collections.Generic;
using System.Reflection;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;

namespace AetherMeter.Services;

public enum JobAnimState
{
    Idle,
    Attack,
    Defend,
    CdhBurst,
}

public sealed class JobSpriteSet
{
    public IReadOnlyList<ISharedImmediateTexture> AttackFrames { get; }
    public IReadOnlyList<ISharedImmediateTexture> DefendFrames { get; }
    public IReadOnlyList<ISharedImmediateTexture> CdhFrames { get; }

    public JobSpriteSet(
        IReadOnlyList<ISharedImmediateTexture> attackFrames,
        IReadOnlyList<ISharedImmediateTexture> defendFrames,
        IReadOnlyList<ISharedImmediateTexture> cdhFrames)
    {
        this.AttackFrames = attackFrames;
        this.DefendFrames = defendFrames;
        this.CdhFrames = cdhFrames;
    }

    public bool HasAny => this.AttackFrames.Count > 0 || this.DefendFrames.Count > 0 || this.CdhFrames.Count > 0;
}

public sealed class JobSpriteManager
{
    private const string ResourcePrefix = "AetherMeter.Assets.Jobs.";

    private static readonly Dictionary<string, string> ClassToJobMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GLA"] = "PLD",
        ["MRD"] = "WAR",
        ["CNJ"] = "WHM",
        ["ACN"] = "SMN",
        ["PGL"] = "MNK",
        ["LNC"] = "DRG",
        ["ROG"] = "NIN",
        ["ARC"] = "BRD",
        ["THM"] = "BLM",
    };

    private readonly Dictionary<string, JobSpriteSet> sets = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> AvailableJobs => this.sets.Keys;

    public JobSpriteManager(ITextureProvider textureProvider)
    {
        var asm = Assembly.GetExecutingAssembly();
        var grouped = new Dictionary<string, (SortedDictionary<int, string> Attack, SortedDictionary<int, string> Defend, SortedDictionary<int, string> Cdh)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var resourceName in asm.GetManifestResourceNames())
        {
            if (!resourceName.StartsWith(ResourcePrefix, StringComparison.OrdinalIgnoreCase) ||
                !resourceName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Expected format: AetherMeter.Assets.Jobs.<JOB>.<state>_<index>.png
            var remainder = resourceName[ResourcePrefix.Length..^4];
            var dotIdx = remainder.IndexOf('.');
            if (dotIdx <= 0 || dotIdx >= remainder.Length - 1)
            {
                continue;
            }

            var job = remainder[..dotIdx].ToUpperInvariant();
            var filePart = remainder[(dotIdx + 1)..];
            var underscoreIdx = filePart.LastIndexOf('_');
            if (underscoreIdx <= 0 || !int.TryParse(filePart[(underscoreIdx + 1)..], out var frameIndex))
            {
                continue;
            }

            var stateName = filePart[..underscoreIdx].ToLowerInvariant();
            if (!grouped.TryGetValue(job, out var buckets))
            {
                buckets = (new SortedDictionary<int, string>(), new SortedDictionary<int, string>(), new SortedDictionary<int, string>());
                grouped[job] = buckets;
            }

            switch (stateName)
            {
                case "attack":
                    buckets.Attack[frameIndex] = resourceName;
                    break;
                case "defend":
                    buckets.Defend[frameIndex] = resourceName;
                    break;
                case "cdh":
                    buckets.Cdh[frameIndex] = resourceName;
                    break;
            }
        }

        foreach (var (job, buckets) in grouped)
        {
            var attack = LoadList(asm, textureProvider, buckets.Attack);
            var defend = LoadList(asm, textureProvider, buckets.Defend);
            var cdh = LoadList(asm, textureProvider, buckets.Cdh);

            var set = new JobSpriteSet(attack, defend, cdh);
            if (set.HasAny)
            {
                this.sets[job] = set;
            }
        }
    }

    public JobSpriteSet? GetForJob(string? jobAbbrev)
    {
        if (string.IsNullOrWhiteSpace(jobAbbrev))
        {
            return null;
        }

        var key = jobAbbrev.Trim().ToUpperInvariant();
        if (ClassToJobMap.TryGetValue(key, out var mapped))
        {
            key = mapped;
        }

        return this.sets.TryGetValue(key, out var set) ? set : null;
    }

    private static List<ISharedImmediateTexture> LoadList(
        Assembly asm,
        ITextureProvider textureProvider,
        SortedDictionary<int, string> resources)
    {
        var list = new List<ISharedImmediateTexture>(resources.Count);
        foreach (var resourceName in resources.Values)
        {
            list.Add(textureProvider.GetFromManifestResource(asm, resourceName));
        }

        return list;
    }
}
