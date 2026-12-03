using System.Text;
using System.Text.Json;
using SE2Core;

namespace SE2BuildPlanner;

/// <summary>A planned block as written to disk. Items and blocks are the game's own ids.</summary>
internal sealed record SavedEntry(Guid Block, string Name, double X, double Y, double Z, Dictionary<Guid, double> Missing);

/// <summary>
/// Keeps the plan next to the save it belongs to, in
/// %APPDATA%\SpaceEngineers2\BuildPlanner\plans\, never inside the game's own save. Each world has one
/// file with a slot for the main save and one per autosave, so loading an older save brings back its plan.
/// </summary>
internal static class PlanStore
{
    private const int MaxSlots = 20;
    private const string MainSlot = "main";
    private static readonly object Lock = new();

    internal sealed record Slot(DateTime SavedAt, List<SavedEntry> Entries);

    /// <summary>Where the plans go. Tests point this elsewhere.</summary>
    internal static string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SpaceEngineers2", "BuildPlanner", "plans");

    public static void Save(string world, string? backup, IReadOnlyList<SavedEntry> entries)
    {
        lock (Lock)
        {
            var slots = Read(world);
            slots[backup ?? MainSlot] = new Slot(DateTime.UtcNow, entries.ToList());
            foreach (var old in slots.Where(s => s.Key != MainSlot).OrderByDescending(s => s.Value.SavedAt).Skip(MaxSlots).ToList())
                slots.Remove(old.Key);
            Directory.CreateDirectory(Folder);
            string path = PathOf(world), temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(slots));
            File.Move(temp, path, overwrite: true); // never leaves a half-written file
        }
    }

    public static List<SavedEntry> Load(string world, string? backup)
    {
        lock (Lock)
            return Read(world).TryGetValue(backup ?? MainSlot, out var slot) ? slot.Entries ?? [] : [];
    }

    private static Dictionary<string, Slot> Read(string world)
    {
        string path = PathOf(world);
        if (!File.Exists(path))
            return new();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, Slot>>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception ex)
        {
            Log.Write($"Saved plan unreadable, starting empty: {ex.Message}");
            return new();
        }
    }

    // World names can hold characters a file name can't, and two names must never share a file.
    private static string PathOf(string world)
    {
        var name = new StringBuilder();
        foreach (char c in world.Take(60))
            name.Append(char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' ? c : '_');
        ulong hash = 14695981039346656037;
        foreach (byte b in Encoding.UTF8.GetBytes(world))
            hash = (hash ^ b) * 1099511628211;
        return Path.Combine(Folder, $"{name}_{hash:x16}.json");
    }
}
