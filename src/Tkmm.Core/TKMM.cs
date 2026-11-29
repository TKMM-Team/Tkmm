global using static TkSharp.Core.Common.TkLocalizationInterface;
using System.Diagnostics;
using System.IO.Compression;
using Microsoft.Extensions.Logging;
using Tkmm.Core.Helpers;
using Tkmm.Core.IO;
using Tkmm.Core.IO.Readers;
using Tkmm.Core.Providers;
using Tkmm.Core.Services;
using Tkmm.Core.TkOptimizer;
using TkSharp;
using TkSharp.Core;
using TkSharp.Core.Extensions;
using TkSharp.Core.Models;
using TkSharp.Extensions.GameBanana.Readers;
using TkSharp.Extensions.LibHac;
using TkSharp.IO.Writers;
using TkSharp.Merging;
using TkSharp.Packaging.IO.Serialization;

namespace Tkmm.Core;

// ReSharper disable once InconsistentNaming
public static class TKMM
{
#if USE_APPDATA
    public static readonly string BaseDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "tkmm2");
#elif SWITCH
    public static readonly string BaseDirectory = "/storage/.tkmm";
#else
    public static readonly string BaseDirectory = AppContext.BaseDirectory;
#endif
    public static readonly string[] MergeOutputFolderTargets = ["romfs", "romfslite", "RomfsLiteEX", "exefs", "cheats", "romfs_metadata.bin"];

    private static readonly TkModReaderProvider ReaderProvider;
    private static ITkThumbnailProvider? _thumbnailProvider;

    private static TkExtensibleRomProvider RomProvider => TkConfig.Shared.CreateRomProvider();
    
#if SWITCH
    public static readonly string MergedOutputFolder = "/flash/atmosphere/contents/0100F2C0115B6000";
#else
    public static string MergedOutputFolder => string.IsNullOrWhiteSpace(Config.Shared.MergeOutput)
        ? Path.Combine(BaseDirectory, "Merged") : Config.Shared.MergeOutput;
#endif

    public static ITkRom GetTkRom() => RomProvider.GetRom();

    public static ITkRom? TryGetTkRom()
        => TryGetTkRom(out _, out _, out _);

    public static ITkRom? TryGetTkRom(out string? error)
        => TryGetTkRom(out _, out _, out error);

    public static ITkRom? TryGetTkRom(out bool hasBaseGame, out bool hasUpdate)
        => TryGetTkRom(out hasBaseGame, out hasUpdate, out _);

    public static ITkRom? TryGetTkRom(out bool hasBaseGame, out bool hasUpdate, out string? error)
        => RomProvider.TryGetRom(out hasBaseGame, out hasUpdate, out error);

    public static Config Config => Config.Shared;

    public static TkModManager ModManager { get; }

    public static Task Initialize(ITkThumbnailProvider thumbnailProvider, CancellationToken ct = default)
    {
        _thumbnailProvider = thumbnailProvider;

        return Task.WhenAll(
            ModManager.Mods.Select(x => Task.Run(() => thumbnailProvider.ResolveThumbnail(x, ct), ct))
        );
    }

    public static async ValueTask<TkMod?> Install(object input, Stream? stream = null, TkModContext? context = null, TkProfile? profile = null, CancellationToken ct = default)
    {
        if (ReaderProvider.GetReader(input) is not { } reader) {
            TkLog.Instance.LogError("Could not locate mod reader for input: '{Input}'", input);
            return null;
        }

        if (await reader.ReadMod(input, stream, context, ct) is not { } mod) {
            TkLog.Instance.LogError("Failed to parse mod from input: '{Input}'", input);
            return null;
        }

        if (_thumbnailProvider?.ResolveThumbnail(mod, ct) is { } resolveThumbnail) {
            await resolveThumbnail;
        }

        ModManager.Import(mod, profile);

#if !SWITCH
        if (ModHasRomfsLiteExFlag(mod)) {
            Config.Shared.UseRomfslite = true;
        }
#endif

        return mod;
    }

    public static async ValueTask Merge(TkProfile profile, string? ipsOutputPath = null, string? mergeOutput = null, CancellationToken ct = default)
    {
        mergeOutput ??= MergedOutputFolder;

#if SWITCH
        // Since the FolderModWriter is writing to the merged output,
        // this path jumps back to write behind that folder.
        ipsOutputPath ??= Path.Combine("..", "..", "exefs_patches", "TKMM");
#endif

        // Keep merge prep off the UI thread so the trivia popup can keep updating.
        await Task.Run(async () => {
            EmptyMergeOutput(mergeOutput);

            ITkModWriter writer = new FolderModWriter(mergeOutput);

            // Atmosphere 20.0+ / TotK Optimizer, or forced by an enabled mod flag.
            if (ShouldUseRomfsLiteEx(profile)) {
                writer = new RomfsLiteExModWriter(writer);
            }

            using var tkRom = GetTkRom();
            string[] locales = Config.Shared.MergeAllMalsLocales
                ? [.. Config.Shared.GameLanguages.Select(language => language.Value)]
                : [Config.Shared.GameLanguage];
            TkMerger merger = new(writer, tkRom, locales, ipsOutputPath);

            var startTime = Stopwatch.GetTimestamp();

            await merger.MergeAsync(GetMergeTargets(profile), ct).ConfigureAwait(false);
            await TkOptimizerService.Context.ApplyAsync(writer, profile, ct).ConfigureAwait(false);

            var delta = Stopwatch.GetElapsedTime(startTime);
            TkLog.Instance.LogInformation("Elapsed time: {TotalMilliseconds}ms", delta.TotalMilliseconds);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Merges exefs, subsdk and cheats
    /// </summary>
    /// <param name="profile"></param>
    /// <param name="ct"></param>
    public static void MergeBasic(TkProfile? profile = null, CancellationToken ct = default)
    {
        DirectoryHelper.DeleteTargetsFromDirectory(MergedOutputFolder, ["cheats", "exefs"],
            target => Path.GetExtension(target.AsSpan()) is not ".ips", recursive: true);

        ITkModWriter writer = new FolderModWriter(MergedOutputFolder);

        var startTime = Stopwatch.GetTimestamp();

        var targets = GetMergeTargets(profile)
            .ToArray();

        TkMerger.MergeCheats(writer, targets);
        TkMerger.MergeExeFs(writer, targets);
        TkMerger.MergeSubSdk(writer, targets);

        var delta = Stopwatch.GetElapsedTime(startTime);
        TkLog.Instance.LogInformation("Elapsed time: {TotalMilliseconds}ms", delta.TotalMilliseconds);
    }

    public static void EmptyMergeOutput(string outputPath)
    {
        DirectoryHelper.DeleteTargetsFromDirectory(outputPath, MergeOutputFolderTargets, recursive: true);
    }

    static TKMM()
    {
        TkChangelogBuilder.Init(RomProvider, BaseDirectory);
        
        var legacyDataFolder = Path.Combine(BaseDirectory, ".data");
        var dataFolder = Path.Combine(BaseDirectory, ".data2");
        
        if (Directory.Exists(legacyDataFolder)) {
            try {
                if (!TkSystemUpdater.UpdateToData2(dataFolder, legacyDataFolder)) {
                    goto SkipLegacyUpdate;
                }
                
                try {
                    Directory.Delete(legacyDataFolder, true);
                }
                catch (Exception ex) {
                    TkLog.Instance.LogError(ex, "Could not delete legacy data folder");
                }
            }
            catch (Exception ex) {
                TkLog.Instance.LogError(ex, "Failed to upgrade legacy data folder");
            }
        } 
        
    SkipLegacyUpdate:
        ModManager = TkModManager.Create(dataFolder);
        ModManager.CurrentProfile = ModManager.GetCurrentProfile();

        ModManager.PropertyChanged += static (_, e) => {
            if (e.PropertyName == nameof(TkModManager.CurrentProfile)) {
                MergeBasic();
            }
        };

        ReaderProvider = new TkModReaderProvider(ModManager, RomProvider);
        ReaderProvider.Register(new GameBananaModReader(ReaderProvider));
        ReaderProvider.Register(new External7zModReader(ModManager, RomProvider, ReaderProvider));

        Span<string> hiddenSystemFolders = [".data", ".data2", ".layout"];
        DirectoryHelper.HideTargetsInDirectory(BaseDirectory, hiddenSystemFolders);

        if (Environment.ProcessPath is null) {
            return;
        }
        
        const string processName = "Tkmm";
        RegistryHelper.CreateGameBananaWebProtocol(processName, Environment.ProcessPath);
        RegistryHelper.CreateFileAssociations(processName, ".tkcl", Environment.ProcessPath);
    }

    public static bool ShouldUseRomfsLiteEx(TkProfile? profile = null)
    {
        profile ??= ModManager.GetCurrentProfile();

        if (HasRomfsLiteExFlag(profile)) {
            return true;
        }

        return Config.Shared.UseRomfslite && TkOptimizerStore.IsProfileEnabled(profile);
    }

    private static bool HasRomfsLiteExFlag(TkProfile profile)
    {
        return profile.Mods.Any(static profileMod => profileMod.IsEnabled && ModHasRomfsLiteExFlag(profileMod.Mod));
    }

    private static bool ModHasRomfsLiteExFlag(TkMod mod)
    {
        const string flagFileName = "romfsliteex.flag";

        var extrasFolder = Path.Combine(ModManager.ModsFolderPath, mod.Id.ToString(), "extras");
        if (!Directory.Exists(extrasFolder)) {
            return false;
        }

        return Directory.EnumerateFiles(extrasFolder)
            .Any(static file => Path.GetFileName(file).Equals(flagFileName, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<TkChangelog> GetMergeTargets(TkProfile? profile = null)
    {
        profile ??= ModManager.GetCurrentProfile();
        var optimizerId = TkOptimizerService.GetStaticId();
        
        var targets = TkModManager.GetMergeTargets(profile, mod => mod.Mod.Id != optimizerId)
            .Append(TkOptimizerService.GetMod(profile));
        
        if (ModsEnabledMalsProvider.CreateDefaultMalsChangelog(Config.Shared.GameLanguage) is { } defaultMalsChangelog)
        {
            targets = targets.Prepend(defaultMalsChangelog);
        }
        
        return targets;
    }

    public static async ValueTask ExportPackage(TkMod target, Stream output)
    {
        await Task.Run(() => {
            var modPath = Path.Combine(ModManager.ModsFolderPath, target.Id.ToString());
            TkPackWriter.Write(output, target);
            ZipFile.CreateFromDirectory(modPath, output);
        });
    }

    public static async ValueTask ExportRomfs(TkMod target, string outputFolderPath, CancellationToken ct = default)
    {
        TkProfile profile = new() {
            Mods = {
                new TkProfileMod(target)
            }
        };
        
        // Make sure the optimizer is disabled
        TkOptimizerStore.CreateStore(profile)
            .IsEnabled = false;

        await Merge(profile, mergeOutput: outputFolderPath, ct: ct);
        TkOptimizerStore.Remove(profile);
    }
}