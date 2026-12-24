// SPDX-License-Identifier: GPL-2.0-or-later
// The static linux-x64 dvdnav-host ships embedded in the plugin DLL (plugin zips lose the executable bit).
// It is written once to Jellyfin's cache folder as an owner-only executable, named by its sha256.
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvdMenus.Sessions;

public sealed class HelperBinary
{
    private readonly object _lock = new();
    private readonly IApplicationPaths _paths;
    private readonly ILogger<HelperBinary> _log;
    private string? _path;
    private DateTime _retryAt;
    internal static TimeSpan RetryAfter { get; set; } = TimeSpan.FromMinutes(1);

    public HelperBinary(IApplicationPaths paths, ILogger<HelperBinary> log)
    {
        _paths = paths;
        _log = log;
    }

    public string Status { get; private set; } = "not checked";

    /// <summary>Path of the helper, or null when this platform/build has none (disc menus are then off).</summary>
    public string? Path
    {
        get
        {
            lock (_lock)
            {
                if (_path is not null && File.Exists(_path)) return _path;
                if (DateTime.UtcNow < _retryAt) return null;
                try { _path = Extract(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // e.g. a full or read-only cache folder: menus are off, item pages still work; try again a bit later
                    _path = null;
                    _retryAt = DateTime.UtcNow + RetryAfter;
                    Status = "could not write the helper to Jellyfin's cache folder: " + e.Message;
                    _log.LogWarning("DVD Menus: {Status}", Status);
                }
                return _path;
            }
        }
    }

    private string? Extract()
    {
        var overridePath = Environment.GetEnvironmentVariable("DVDMENUS_HOST");
        if (!string.IsNullOrEmpty(overridePath) && File.Exists(overridePath))
        {
            Status = "using DVDMENUS_HOST";
            return overridePath;
        }
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            Status = $"no helper for {RuntimeInformation.OSDescription} {RuntimeInformation.ProcessArchitecture}";
            return null;
        }
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("dvdnav-host");
        if (s is null)
        {
            Status = "this build has no helper";
            return null;
        }
        var bytes = new byte[s.Length];
        s.ReadExactly(bytes);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var dir = System.IO.Path.Combine(_paths.CachePath, "dvdmenus");
        Directory.CreateDirectory(dir);
        var target = System.IO.Path.Combine(dir, $"dvdnav-host-{sha[..16]}");
        if (!File.Exists(target) || Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(target))) != sha)
        {
            var tmp = target + ".tmp";
            File.Delete(tmp); // left read-only by an interrupted start: it could not be overwritten
            File.WriteAllBytes(tmp, bytes);
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            File.Move(tmp, target, true);
            foreach (var old in Directory.EnumerateFiles(dir, "dvdnav-host-*").Where(f => f != target))
            {
                try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        Status = $"ready ({sha[..16]})";
        _log.LogInformation("DVD Menus: helper at {Path}", target);
        return target;
    }
}
