using System.IO;
using System.Text.Json;
using SamaLcd.Themes;

namespace SamaLcd.App.Editor;

/// <summary>The theme being edited: folder, dirty flag and undo/redo (JSON snapshots).</summary>
public sealed class ThemeDocument
{
    private readonly Stack<string> _undo = new();
    private readonly Stack<string> _redo = new();

    public Theme Theme { get; private set; }
    public string Folder { get; private set; }
    public bool Dirty { get; private set; }
    public event Action? Changed;
    /// <summary>The theme object was replaced (undo/redo/reload): renderers must be recreated.</summary>
    public event Action? Replaced;

    public ThemeDocument(Theme theme, string folder)
    {
        Theme = theme;
        Folder = folder;
        Theme.Folder = folder;
    }

    public static ThemeDocument Open(string folder) => new(Theme.Load(folder), folder);

    public static ThemeDocument CreateNew(string folder, string name, int width, int height)
    {
        Directory.CreateDirectory(folder);
        var t = new Theme { Name = name, Width = width, Height = height, Background = "#0B1020" };
        t.Elements.Add(new TextElement
        {
            Name = "Time",
            X = width / 2f,
            Y = height / 2f - 50,
            Align = TextAlign.Center,
            Font = new FontSpec { Size = Math.Min(width, height) / 5f, Bold = true },
            Data = new DataBinding { Source = "TIME", Sub = "h:m" },
        });
        var doc = new ThemeDocument(t, folder) { Dirty = true };
        doc.Save();
        return doc;
    }

    private string Snapshot() => JsonSerializer.Serialize(Theme, Theme.Json);

    /// <summary>Call before every user edit so it can be undone.</summary>
    public void BeginChange()
    {
        _undo.Push(Snapshot());
        if (_undo.Count > 200) TrimUndo();
        _redo.Clear();
    }

    private void TrimUndo()
    {
        var keep = _undo.Take(150).Reverse().ToList();
        _undo.Clear();
        foreach (var s in keep) _undo.Push(s);
    }

    /// <summary>Call after an edit has been applied.</summary>
    public void EndChange()
    {
        KeepGroupsTogether(Theme.Elements);
        Dirty = true;
        Changed?.Invoke();
    }

    /// <summary>Make each group's members consecutive in the layer order, at the position of its top-most member.</summary>
    public static void KeepGroupsTogether(List<Element> list)
    {
        if (!list.Any(e => e.Group != null)) return;
        var result = new List<Element>(list.Count);
        var placed = new HashSet<string>();
        // walk top-most first, so a group lands where its top-most member was
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var e = list[i];
            if (e.Group == null) { result.Add(e); continue; }
            if (!placed.Add(e.Group)) continue;
            for (int k = i; k >= 0; k--)
                if (list[k].Group == e.Group) result.Add(list[k]);
        }
        result.Reverse();
        if (result.SequenceEqual(list)) return;
        list.Clear();
        list.AddRange(result);
    }

    public void Edit(Action change)
    {
        BeginChange();
        change();
        EndChange();
    }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public void Undo()
    {
        if (!CanUndo) return;
        _redo.Push(Snapshot());
        Restore(_undo.Pop());
    }

    public void Redo()
    {
        if (!CanRedo) return;
        _undo.Push(Snapshot());
        Restore(_redo.Pop());
    }

    private void Restore(string json)
    {
        Theme = JsonSerializer.Deserialize<Theme>(json, Theme.Json)!;
        Theme.Folder = Folder;
        Dirty = true;
        Replaced?.Invoke();
        Changed?.Invoke();
    }

    public void Save()
    {
        Theme.Save(Folder);
        Dirty = false;
        Changed?.Invoke();
    }

    public void SaveAs(string folder)
    {
        Directory.CreateDirectory(folder);
        // bring along every asset (images, fonts, videos)
        foreach (var f in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(Folder, f);
            if (rel.Equals("theme.json", StringComparison.OrdinalIgnoreCase)) continue;
            var dst = Path.Combine(folder, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(f, dst, overwrite: true);
        }
        Folder = folder;
        Theme.Folder = folder;
        Save();
        Replaced?.Invoke();
    }

    /// <summary>Copy a file into the theme folder (if it is not already inside) and return its relative path.</summary>
    public string ImportAsset(string file, string subfolder = "")
    {
        var full = Path.GetFullPath(file);
        if (full.StartsWith(Path.GetFullPath(Folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return Path.GetRelativePath(Folder, full);
        string dir = Path.Combine(Folder, subfolder);
        Directory.CreateDirectory(dir);
        string name = Path.GetFileName(file);
        string dst = Path.Combine(dir, name);
        int n = 1;
        while (File.Exists(dst) && new FileInfo(dst).Length != new FileInfo(file).Length)
            dst = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(name)}_{n++}{Path.GetExtension(name)}");
        File.Copy(file, dst, overwrite: true);
        return Path.GetRelativePath(Folder, dst);
    }
}
