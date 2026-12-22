using Microsoft.Win32;
using System.IO;

namespace SystemOptimizer.Core.RegistryOperations;

public sealed record RegistryValueData(RegistryValueKind Kind, string? Text = null,
    long Number = 0, byte[]? Bytes = null, string[]? Strings = null)
{
    public object ToObject() => Kind switch
    {
        RegistryValueKind.String or RegistryValueKind.ExpandString when Text != null => Text,
        RegistryValueKind.DWord => checked((int)Number),
        RegistryValueKind.QWord => Number,
        RegistryValueKind.Binary or RegistryValueKind.None when Bytes != null => Bytes,
        RegistryValueKind.MultiString when Strings != null => Strings,
        _ => throw new InvalidDataException("Unsupported or incomplete registry value data.")
    };

    public static RegistryValueData FromObject(object value, RegistryValueKind kind) => kind switch
    {
        RegistryValueKind.String or RegistryValueKind.ExpandString => new(kind, Text: (string)value),
        RegistryValueKind.DWord => new(kind, Number: (int)value),
        RegistryValueKind.QWord => new(kind, Number: (long)value),
        RegistryValueKind.Binary or RegistryValueKind.None => new(kind, Bytes: (byte[])value),
        RegistryValueKind.MultiString => new(kind, Strings: (string[])value),
        _ => throw new InvalidDataException("Unsupported registry value kind.")
    };

    public bool SameAs(RegistryValueData? other) => other != null && Kind == other.Kind &&
        Text == other.Text && Number == other.Number &&
        (Bytes ?? []).SequenceEqual(other.Bytes ?? []) &&
        (Strings ?? []).SequenceEqual(other.Strings ?? []);
}

public sealed record RegistryValueState(bool Exists, RegistryValueData? Data, string[] MissingKeys);

// The pilot accepts no imported registry path. Journal data cannot redirect elevated writes.
public static class ClassicMenuTarget
{
    public const string ActionId = "shell.classic-context-menu";
    public const string Key = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32";
    public static readonly RegistryValueData Desired = new(RegistryValueKind.String, Text: "");
    public static string Preview => $"Set the default value of HKCU\\{Key} to an empty string. " +
        "Capture the original value and missing keys first. Explorer will not be restarted; " +
        "the visible effect may require signing out and back in. Restore uses the saved original state.";
}

public interface IRegistryValueStore
{
    RegistryValueState Capture();
    void Apply();
    void Restore(RegistryValueState state);
}

public interface IRegistryTree
{
    bool KeyExists(string path);
    RegistryValueData? ReadDefault(string path);
    void WriteDefault(string path, RegistryValueData data);
    void DeleteDefault(string path);
    void DeleteKeyIfEmpty(string path);
}

public sealed class WindowsClassicMenuStore(IRegistryTree? tree = null) : IRegistryValueStore
{
    private readonly IRegistryTree _tree = tree ?? new CurrentUserRegistryTree();

    public RegistryValueState Capture()
    {
        var missing = new List<string>();
        string path = "";
        foreach (var segment in ClassicMenuTarget.Key.Split('\\'))
        {
            path = path.Length == 0 ? segment : path + "\\" + segment;
            if (!_tree.KeyExists(path)) missing.Add(path);
        }
        var data = _tree.ReadDefault(ClassicMenuTarget.Key);
        return new(data != null, data, missing.ToArray());
    }

    public void Apply() => _tree.WriteDefault(ClassicMenuTarget.Key, ClassicMenuTarget.Desired);

    public void Restore(RegistryValueState state)
    {
        if (state.Exists)
            _tree.WriteDefault(ClassicMenuTarget.Key, state.Data ?? throw new InvalidDataException("Missing original value."));
        else
        {
            _tree.DeleteDefault(ClassicMenuTarget.Key);
            foreach (string path in state.MissingKeys.Reverse()) _tree.DeleteKeyIfEmpty(path);
        }
    }
}

internal sealed class CurrentUserRegistryTree : IRegistryTree
{
    private static RegistryKey OpenRoot() => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
    public bool KeyExists(string path)
    {
        using var root = OpenRoot();
        using var key = root.OpenSubKey(path);
        return key != null;
    }
    public RegistryValueData? ReadDefault(string path)
    {
        using var root = OpenRoot();
        using var key = root.OpenSubKey(path);
        if (key?.GetValueNames().Contains("", StringComparer.OrdinalIgnoreCase) != true) return null;
        object? raw = key.GetValue("", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (raw == null) return null;
        return RegistryValueData.FromObject(raw, key.GetValueKind(""));
    }
    public void WriteDefault(string path, RegistryValueData data)
    {
        using var root = OpenRoot();
        using var key = root.CreateSubKey(path, writable: true) ?? throw new IOException("Could not open registry key for writing.");
        key.SetValue("", data.ToObject(), data.Kind);
        key.Flush();
    }
    public void DeleteDefault(string path)
    {
        using var root = OpenRoot();
        using var key = root.OpenSubKey(path, writable: true);
        key?.DeleteValue("", throwOnMissingValue: false);
    }
    public void DeleteKeyIfEmpty(string path)
    {
        using var root = OpenRoot();
        bool empty;
        using (var key = root.OpenSubKey(path))
            empty = key != null && key.ValueCount == 0 && key.SubKeyCount == 0;
        if (empty) root.DeleteSubKey(path, throwOnMissingSubKey: false);
    }
}
