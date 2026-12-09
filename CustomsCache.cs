using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Arcade.UI.SongSelect;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Rhythm;
using UnityEngine;

namespace CustomsCache;

/// <summary>
/// The arcade song select rebuilds its whole song database every time its scene
/// loads (entering arcade, and Back from every score screen): it decodes every
/// custom cover.png at full size, parses every chart, and scans the high-score list
/// once per chart, all in one frame. This plugin keeps that work between loads:
///
/// - Custom songs are cached per CustomSongs folder and rebuilt only when the
///   folder's files change (name, size or write time of any top-level file), so
///   charts installed, replaced or deleted while the game runs still show up.
/// - Covers are loaded exactly as the game loads them, once, and kept.
/// - Chart headers are parsed once per distinct file content.
/// - High scores are indexed once per rebuild instead of scanned once per chart.
/// </summary>
[BepInPlugin(Guid, "Customs Cache", Version)]
public sealed class Plugin : BaseUnityPlugin
{
    public const string Guid = "seridescent.unbeatable.customscache";
    public const string Version = "0.1.0";

    internal static ManualLogSource Log;

    private void Awake()
    {
        Log = Logger;
        new Harmony(Guid).PatchAll(typeof(Plugin).Assembly);
        Log.LogInfo("loaded");
    }
}

/// <summary>Times every rebuild, and marks it so the other patches only act inside it.</summary>
[HarmonyPatch(typeof(ArcadeSongDatabase), nameof(ArcadeSongDatabase.LoadDatabase))]
internal static class LoadDatabasePatch
{
    internal static bool Active;

    private static void Prefix(out Stopwatch __state)
    {
        __state = Stopwatch.StartNew();
        Active = true;
        ScoresPatch.BuildIndex();
    }

    private static void Finalizer(Stopwatch __state, ArcadeSongDatabase __instance)
    {
        Active = false;
        ScoresPatch.Index = null;
        Plugin.Log.LogInfo($"song database rebuilt in {__state.ElapsedMilliseconds} ms " +
                           $"({__instance.SongDatabase?.Count ?? 0} charts)");
    }
}

/// <summary>Replaces LoadCustoms with a per-folder cache.</summary>
[HarmonyPatch(typeof(ArcadeSongDatabase), "LoadCustoms")]
internal static class LoadCustomsPatch
{
    private sealed class Entry
    {
        public string Fingerprint;
        public BeatmapIndex.Song Song;
    }

    private static readonly Dictionary<string, Entry> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly BeatmapIndex.Category CustomCategory =
        (BeatmapIndex.Category)AccessTools.Field(typeof(ArcadeSongDatabase), "customCategory").GetValue(null);

    private static bool Prefix(BeatmapParserEngine.SectionTypes ____beatmapSectionsToRead,
        ref List<BeatmapIndex.Song> __result)
    {
        var sw = Stopwatch.StartNew();
        var root = Path.Combine(Application.persistentDataPath, "CustomSongs");
        var songs = new List<BeatmapIndex.Song>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int reused = 0, built = 0;
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            seen.Add(folder);
            try
            {
                if (Refresh(folder, ____beatmapSectionsToRead, out var song)) built++;
                else reused++;
                if (song != null) songs.Add(song);
            }
            catch (Exception e)
            {
                // A folder being swapped in or deleted right now. The game would throw
                // out of the whole rebuild; skip just this one and retry next time.
                Cache.Remove(folder);
                Plugin.Log.LogWarning($"skipped {Path.GetFileName(folder)}: {e.Message}");
            }
        }
        foreach (var gone in Cache.Keys.Where(k => !seen.Contains(k)).ToList())
            Cache.Remove(gone);
        Plugin.Log.LogInfo($"custom songs: {reused} cached, {built} loaded, {sw.ElapsedMilliseconds} ms");
        __result = songs;
        return false;
    }

    /// <summary>The folder's song, rebuilt if its files changed. True if it was rebuilt.</summary>
    internal static bool Refresh(string folder, BeatmapParserEngine.SectionTypes sections, out BeatmapIndex.Song song)
    {
        var fingerprint = Fingerprint(folder);
        if (Cache.TryGetValue(folder, out var entry) && entry.Fingerprint == fingerprint)
        {
            song = entry.Song;
            return false;
        }
        song = Build(folder, sections);
        Cache[folder] = new Entry { Fingerprint = fingerprint, Song = song };
        return true;
    }

    /// <summary>Every top-level file's name, size and write time.</summary>
    private static string Fingerprint(string folder)
    {
        var sb = new StringBuilder();
        foreach (var f in new DirectoryInfo(folder).GetFiles().OrderBy(f => f.Name, StringComparer.Ordinal))
            sb.Append(f.Name).Append('|').Append(f.Length).Append('|').Append(f.LastWriteTimeUtc.Ticks).Append('\n');
        return sb.ToString();
    }

    /// <summary>The game's LoadCustoms, for one folder.</summary>
    private static BeatmapIndex.Song Build(string folder, BeatmapParserEngine.SectionTypes sections)
    {
        var cover = Covers.Load(Path.Combine(folder, "cover.png"));
        string video = null;
        if (File.Exists(Path.Combine(folder, "video.mp4"))) video = Path.Combine(folder, "video.mp4");
        if (File.Exists(Path.Combine(folder, "video.webm"))) video = Path.Combine(folder, "video.webm");

        BeatmapIndex.Song song = null;
        foreach (var file in Directory.EnumerateFiles(folder, "*.txt", SearchOption.TopDirectoryOnly))
        {
            var beatmap = BeatmapParser.ParseBeatmap(File.ReadAllText(file), sections);
            song ??= BeatmapIndex.Song.CreateCustomSong(beatmap, CustomCategory, folder, cover, video);
            try
            {
                song.AddBeatmapToCustomSong(beatmap, file, Path.GetFileName(file));
            }
            catch (Exception)
            {
                // Same as the game: bad difficulty name or a duplicate slot.
            }
        }
        return song;
    }
}

internal static class Covers
{
    /// <summary>
    /// Exactly the game's cover loading: full size, readable, mip chain, default
    /// sprite settings. Only kept alive between scene loads.
    /// </summary>
    public static Sprite Load(string path)
    {
        if (!File.Exists(path)) return null;
        var tex = new Texture2D(2, 2);
        tex.LoadImage(File.ReadAllBytes(path));
        var sprite = Sprite.Create(tex, new Rect(0f, 0f, tex.width, tex.height), Vector2.zero);
        tex.hideFlags = HideFlags.DontUnloadUnusedAsset;
        sprite.hideFlags = HideFlags.DontUnloadUnusedAsset;
        return sprite;
    }
}

/// <summary>
/// Inside a rebuild, parse each distinct chart text once per session. The song list
/// only reads the parsed charts (metadata and timing points for display and the
/// preview's beat), never changes them.
/// </summary>
[HarmonyPatch(typeof(BeatmapParserEngine), nameof(BeatmapParserEngine.ReadBeatmap))]
internal static class ReadBeatmapPatch
{
    private static readonly Dictionary<(ulong, int, BeatmapParserEngine.SectionTypes), Beatmap> Cache = new();

    private static bool Prefix(string contents, ref Beatmap beatmap, BeatmapParserEngine.SectionTypes loadedSections,
        out (ulong, int, BeatmapParserEngine.SectionTypes)? __state)
    {
        __state = null;
        if (!LoadDatabasePatch.Active || contents == null) return true;
        var key = (Fnv1a(contents), contents.Length, loadedSections);
        if (Cache.TryGetValue(key, out var cached) && cached)
        {
            if (beatmap && beatmap != cached) UnityEngine.Object.Destroy(beatmap);
            beatmap = cached;
            return false;
        }
        __state = key;
        return true;
    }

    private static void Postfix(ref Beatmap beatmap, (ulong, int, BeatmapParserEngine.SectionTypes)? __state)
    {
        if (__state is not { } key || !beatmap) return;
        beatmap.hideFlags = HideFlags.DontUnloadUnusedAsset;
        Cache[key] = beatmap;
    }

    private static ulong Fnv1a(string s)
    {
        var h = 14695981039346656037UL;
        foreach (var c in s) { h ^= c; h *= 1099511628211UL; }
        return h;
    }
}

/// <summary>Inside a rebuild, answer GetAllScores from an index built once.</summary>
[HarmonyPatch(typeof(HighScoreList), nameof(HighScoreList.GetAllScores))]
internal static class ScoresPatch
{
    internal static Dictionary<string, List<KeyValuePair<string, HighScoreItem>>> Index;

    internal static void BuildIndex()
    {
        Index = null;
        var all = FileStorage.highscores?._highScores;
        if (all == null) return;
        var index = new Dictionary<string, List<KeyValuePair<string, HighScoreItem>>>();
        foreach (var kv in all)
        {
            // GetAllScores(song) matches keys starting with song + "\" and keys the
            // result by the text from the key's last backslash on.
            var tail = kv.Key.Substring(kv.Key.LastIndexOf('\\') is var l and >= 0 ? l : kv.Key.Length);
            for (var i = kv.Key.IndexOf('\\'); i >= 0; i = kv.Key.IndexOf('\\', i + 1))
            {
                var prefix = kv.Key.Substring(0, i);
                if (!index.TryGetValue(prefix, out var list)) index[prefix] = list = new();
                list.Add(new KeyValuePair<string, HighScoreItem>(tail, kv.Value));
            }
        }
        Index = index;
    }

    private static bool Prefix(HighScoreList __instance, string song, ref Dictionary<string, HighScoreItem> __result)
    {
        if (!LoadDatabasePatch.Active || Index == null || __instance._highScores != FileStorage.highscores?._highScores)
            return true;
        var result = new Dictionary<string, HighScoreItem>();
        if (Index.TryGetValue(song, out var list))
            foreach (var kv in list)
                result[kv.Key] = kv.Value; // ToDictionary would throw on a duplicate; last wins is gentler.
        __result = result;
        return false;
    }
}
