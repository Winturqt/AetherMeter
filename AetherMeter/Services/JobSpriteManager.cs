using System;
using System.Collections.Generic;
using System.IO;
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
    private const string UniversalKey = "ALL";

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

    private readonly ITextureProvider textureProvider;
    private readonly IPluginLog log;
    private readonly Dictionary<string, JobSpriteSet> defaultSets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JobSpriteSet> customSets = new(StringComparer.OrdinalIgnoreCase);
    private readonly object sync = new();

    public string DefaultCustomFolder { get; }
    public bool UseCustomOverrides { get; set; } = true;
    public int CustomOverrideCount
    {
        get
        {
            lock (this.sync)
            {
                return this.customSets.Count;
            }
        }
    }

    public IReadOnlyCollection<string> AvailableJobs => this.defaultSets.Keys;

    public JobSpriteManager(ITextureProvider textureProvider, IPluginLog log, string pluginConfigDirectory)
    {
        this.textureProvider = textureProvider;
        this.log = log;
        this.DefaultCustomFolder = Path.Combine(pluginConfigDirectory, "CustomSprites");

        LoadEmbeddedDefaults();
    }

    public string ResolveCustomFolder(string? configuredPath)
    {
        return string.IsNullOrWhiteSpace(configuredPath)
            ? this.DefaultCustomFolder
            : configuredPath.Trim();
    }

    public void EnsureCustomFolderWithGuide(string? configuredPath)
    {
        var folder = ResolveCustomFolder(configuredPath);
        Directory.CreateDirectory(folder);

        var guidePath = Path.Combine(folder, "HOW_TO_USE.txt");
        if (!File.Exists(guidePath))
        {
            const string guideText = """
                AetherMeter Custom Sprite Animations
                ====================================

                Drop your own transparent PNG animation frames into a job folder inside this directory!

                Folder examples:
                  PLD\   WAR\   DRK\   GNB\
                  WHM\   SCH\   AST\   SGE\
                  MNK\   DRG\   NIN\   SAM\   RPR\   VPR\
                  BRD\   MCH\   DNC\
                  BLM\   SMN\   RDM\   PCT\   BLU\   BST\
                  ALL\   (applies to every job that doesn't have its own custom folder)

                File naming inside each job folder (any number of frames, starting at 0):
                  attack_0.png, attack_1.png, attack_2.png   -> Actively dealing damage
                  defend_0.png, defend_1.png, defend_2.png   -> No new attacks for 7 seconds (downtime)
                  cdh_0.png,    cdh_1.png,    cdh_2.png      -> Crit + Direct Hit burst

                Tips:
                  - Recommended size: 64x64 or 128x128 transparent PNGs facing RIGHT.
                  - Partial overrides work! For example, if you only add cdh_0..2.png for SAM,
                    AetherMeter keeps the built-in default attack and defend animations for SAM.
                  - Click "Reload Sprites" in /am config -> Appearance to apply changes live!
                """;
            File.WriteAllText(guidePath, guideText);
        }
    }

    public void ReloadCustomSprites(string? configuredPath)
    {
        var folder = ResolveCustomFolder(configuredPath);
        var loaded = new Dictionary<string, JobSpriteSet>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (Directory.Exists(folder))
            {
                foreach (var dir in Directory.EnumerateDirectories(folder))
                {
                    var jobKey = Path.GetFileName(dir).Trim().ToUpperInvariant();
                    if (string.IsNullOrWhiteSpace(jobKey))
                    {
                        continue;
                    }

                    var attack = new SortedDictionary<int, string>();
                    var defend = new SortedDictionary<int, string>();
                    var cdh = new SortedDictionary<int, string>();

                    foreach (var file in Directory.EnumerateFiles(dir, "*.png"))
                    {
                        var stem = Path.GetFileNameWithoutExtension(file);
                        var underscoreIdx = stem.LastIndexOf('_');
                        if (underscoreIdx <= 0 || !int.TryParse(stem[(underscoreIdx + 1)..], out var frameIndex))
                        {
                            continue;
                        }

                        var stateName = stem[..underscoreIdx].ToLowerInvariant();
                        switch (stateName)
                        {
                            case "attack":
                                attack[frameIndex] = file;
                                break;
                            case "defend":
                                defend[frameIndex] = file;
                                break;
                            case "cdh":
                                cdh[frameIndex] = file;
                                break;
                        }
                    }

                    var set = new JobSpriteSet(
                        LoadFileList(attack),
                        LoadFileList(defend),
                        LoadFileList(cdh));

                    if (set.HasAny)
                    {
                        loaded[jobKey] = set;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            this.log.Warning($"Failed to load custom sprites from '{folder}': {ex.Message}");
        }

        lock (this.sync)
        {
            this.customSets.Clear();
            foreach (var (k, v) in loaded)
            {
                this.customSets[k] = v;
            }
        }

        if (loaded.Count > 0)
        {
            this.log.Information($"Loaded custom sprite overrides for {loaded.Count} job folder(s) from {folder}");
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

        this.defaultSets.TryGetValue(key, out var fallback);

        if (!this.UseCustomOverrides)
        {
            return fallback;
        }

        JobSpriteSet? custom = null;
        lock (this.sync)
        {
            if (!this.customSets.TryGetValue(key, out custom))
            {
                this.customSets.TryGetValue(UniversalKey, out custom);
            }
        }

        if (custom == null)
        {
            return fallback;
        }

        if (fallback == null)
        {
            return custom;
        }

        // Per-state override with automatic fallback to built-in defaults.
        return new JobSpriteSet(
            custom.AttackFrames.Count > 0 ? custom.AttackFrames : fallback.AttackFrames,
            custom.DefendFrames.Count > 0 ? custom.DefendFrames : fallback.DefendFrames,
            custom.CdhFrames.Count > 0 ? custom.CdhFrames : fallback.CdhFrames);
    }

    private void LoadEmbeddedDefaults()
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
            var set = new JobSpriteSet(
                LoadResourceList(asm, buckets.Attack),
                LoadResourceList(asm, buckets.Defend),
                LoadResourceList(asm, buckets.Cdh));

            if (set.HasAny)
            {
                this.defaultSets[job] = set;
            }
        }
    }

    private List<ISharedImmediateTexture> LoadResourceList(Assembly asm, SortedDictionary<int, string> resources)
    {
        var list = new List<ISharedImmediateTexture>(resources.Count);
        foreach (var resourceName in resources.Values)
        {
            list.Add(this.textureProvider.GetFromManifestResource(asm, resourceName));
        }

        return list;
    }

    private List<ISharedImmediateTexture> LoadFileList(SortedDictionary<int, string> files)
    {
        var list = new List<ISharedImmediateTexture>(files.Count);
        foreach (var filePath in files.Values)
        {
            list.Add(this.textureProvider.GetFromFile(filePath));
        }

        return list;
    }
}
