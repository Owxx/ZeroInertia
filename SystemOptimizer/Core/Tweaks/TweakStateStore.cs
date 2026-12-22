using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using SystemOptimizer.Core.Recovery;

namespace SystemOptimizer.Core.Tweaks
{
    /// <summary>
    /// Durable per-tweak pre-change state store under %LOCALAPPDATA%\ZeroInertia\tweak-state\.
    /// Captures exact original Windows service/power/registry settings on first Apply so Revert
    /// restores the user's true prior configuration rather than hardcoded defaults.
    /// </summary>
    internal static class TweakStateStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, MaxDepth = 8 };

        internal static string GetDefaultDirectory() =>
            Path.Combine(SystemOptimizer.Core.AppPaths.LocalData, "tweak-state");

        internal static string GetStatePath(string key, string? directoryOverride = null)
        {
            if (string.IsNullOrWhiteSpace(key))
                throw new ArgumentException("State key cannot be empty.", nameof(key));
            string dir = directoryOverride ?? GetDefaultDirectory();
            return Path.Combine(dir, $"{key}.json");
        }

        /// <summary>
        /// Null only when nothing was saved. Use this before changing or restoring anything: a file that cannot be read
        /// must not be mistaken for "no record", or defaults would be written over the user's real settings.
        /// </summary>
        internal static T? Read<T>(string key, string? directoryOverride = null) where T : class
        {
            string path = LocalStorage.ValidatePath(GetStatePath(key, directoryOverride));
            if (!File.Exists(path)) return null;
            try
            {
                return JsonSerializer.Deserialize<T>(LocalStorage.ReadBounded(path, 65_536), JsonOptions)
                    ?? throw new InvalidDataException("The file is empty.");
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"The saved original settings could not be read, so nothing was changed. File: {path}. {ex.Message}", ex);
            }
        }

        /// <summary>For status display only: an unreadable file counts as no record.</summary>
        internal static T? Load<T>(string key, string? directoryOverride = null) where T : class
        {
            try { return Read<T>(key, directoryOverride); }
            catch (Exception ex)
            {
                Debug.WriteLine($"TweakStateStore.Load({key}) notice: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Saves the original state only if no prior snapshot exists yet, preventing repeated Apply calls
        /// from overwriting the user's real pre-tweak baseline with already-tweaked values.
        /// Returns true when this call saved it.
        /// </summary>
        internal static bool SaveIfAbsent<T>(string key, T state, string? directoryOverride = null) where T : class
        {
            if (Read<T>(key, directoryOverride) != null) return false;
            Save(key, state, directoryOverride);
            return true;
        }

        internal static void Save<T>(string key, T state, string? directoryOverride = null) where T : class
        {
            string path = LocalStorage.ValidatePath(GetStatePath(key, directoryOverride));
            string dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            LocalStorage.ValidatePath(dir);
            LocalStorage.WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions));
        }

        internal static void Delete(string key, string? directoryOverride = null)
        {
            try
            {
                string path = GetStatePath(key, directoryOverride);
                if (File.Exists(path)) File.Delete(path);
                string prev = path + ".previous";
                if (File.Exists(prev)) File.Delete(prev);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"TweakStateStore.Delete({key}) notice: {ex.Message}");
            }
        }

        internal static bool IsServiceDisabled(string serviceName)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", writable: false);
                return key?.GetValue("Start") is int s && s == 4;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"IsServiceDisabled({serviceName}): {ex.Message}");
                return false;
            }
        }

        internal static string ResolveScStartType(ServiceStateSnapshot? snapshot, string fallbackStartType)
        {
            if (snapshot?.StartMode is not int mode)
                return fallbackStartType;

            return mode switch
            {
                2 => snapshot.DelayedAutostart == 1 ? "delayed-auto" : "auto",
                3 => "demand",
                4 => "disabled",
                _ => fallbackStartType
            };
        }
    }
}
