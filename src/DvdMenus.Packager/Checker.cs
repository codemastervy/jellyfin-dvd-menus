// SPDX-License-Identifier: GPL-2.0-or-later
// check: reads every .dvdmenu of a library again (checksums, manifest, the MKVs it names) to find damaged or
// incomplete packages, e.g. after a disk problem or a copy to another server. Changes nothing.
using DvdMenus.Format.Sidecar;

namespace DvdMenus.Packager;

public sealed record CheckResult(string Sidecar, IReadOnlyList<string> Problems);

public static class Checker
{
    /// <summary>Every .dvdmenu under a folder (or the one file given). Folders that cannot be read are skipped, links are not followed.</summary>
    public static IEnumerable<string> Find(string path)
    {
        if (File.Exists(path)) return new[] { path };
        if (!Directory.Exists(path)) throw new SourceException($"not found: {path}");
        return Directory.EnumerateFiles(path, "*.dvdmenu", new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, MaxRecursionDepth = 8,
        }).Where(f => !f.Contains("/.dvd-packager-staging/", StringComparison.Ordinal)).Order(StringComparer.Ordinal);
    }

    public static CheckResult Check(string sidecar, CancellationToken ct = default)
    {
        var problems = new List<string>();
        try
        {
            using var a = SidecarArchive.Open(sidecar);
            foreach (var e in a.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (!a.Verify(e.Name)) problems.Add($"{e.Name} is damaged");
                if (problems.Count >= 20) { problems.Add("…"); break; }
            }
            var m = Manifest.Parse(a.ReadAll("manifest.json"), a);
            var folder = Path.GetDirectoryName(Path.GetFullPath(sidecar))!;
            foreach (var t in m.Titles)
            {
                var f = new FileInfo(Path.Combine(folder, t.File));
                if (!f.Exists) problems.Add($"{t.File} is missing");
                else if (f.Length == 0) problems.Add($"{t.File} is empty");
            }
        }
        catch (Exception e) when (e is SidecarFormatException or IOException or UnauthorizedAccessException) { problems.Add(e.Message); }
        return new CheckResult(sidecar, problems);
    }
}
