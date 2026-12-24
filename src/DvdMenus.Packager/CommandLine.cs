// SPDX-License-Identifier: GPL-2.0-or-later
using System.Globalization;

namespace DvdMenus.Packager;

/// <summary>Strict arguments: an unknown or misspelt option is an error ("--dryrun" must not start a real conversion).</summary>
public sealed class CommandLine
{
    private static readonly string[] Common = { "--verbose" };
    private static readonly Dictionary<string, (string[] Values, string[] Flags)> Commands = new(StringComparer.Ordinal)
    {
        ["convert"] = (new[] { "--library", "--name", "--work", "--hevc-quality" },
            new[] { "--hevc", "--no-mpeg2-clips", "--dry-run", "--force", "--allow-map-drift", "--keep-work" }),
        ["watch"] = (new[] { "--library", "--interval", "--work" }, new[] { "--once", "--hevc" }),
        ["verify"] = (new[] { "--source", "--walks", "--seed" }, Array.Empty<string>()),
        ["check"] = (Array.Empty<string>(), Array.Empty<string>()),
    };

    private readonly Dictionary<string, string?> _opts = new(StringComparer.Ordinal);

    public string Command { get; }
    public List<string> Positional { get; } = new();

    public CommandLine(IReadOnlyList<string> args)
    {
        Command = args[0];
        if (!Commands.TryGetValue(Command, out var spec)) throw new UsageException($"unknown command '{Command}'");
        var onlyPaths = false;
        for (var i = 1; i < args.Count; i++)
        {
            var a = args[i];
            if (onlyPaths || !a.StartsWith("--", StringComparison.Ordinal)) { Positional.Add(a); continue; }
            if (a == "--") { onlyPaths = true; continue; }
            if (spec.Values.Contains(a))
            {
                if (i + 1 >= args.Count) throw new UsageException($"{a} needs a value");
                _opts[a] = args[++i];
            }
            else if (spec.Flags.Contains(a) || Common.Contains(a)) _opts[a] = null;
            else throw new UsageException($"unknown option {a} for {Command}");
        }
        if (Positional.Count != 1) throw new UsageException($"{Command} needs one path, got {Positional.Count}");
    }

    public string Path => Positional[0];
    public string? Get(string k) => _opts.GetValueOrDefault(k);
    public bool Flag(string k) => _opts.ContainsKey(k);
    public string Need(string k) => Get(k) is { Length: > 0 } v ? v : throw new UsageException($"{Command} needs {k}");

    public int Int(string k, int fallback, int min, int max)
    {
        if (Get(k) is not { } s) return fallback;
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v >= min && v <= max
            ? v : throw new UsageException($"{k} must be a number from {min} to {max}");
    }
}

public sealed class UsageException : Exception
{
    public UsageException(string message) : base(message) { }
}
