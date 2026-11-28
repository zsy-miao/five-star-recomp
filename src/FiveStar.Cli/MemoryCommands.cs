// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Cli.Archive;
using FiveStar.Cli.Memory;
using FiveStar.Formats.Memory;

namespace FiveStar.Cli;

/// <summary>The <c>fivestar memory</c> commands: read what the loader's memory tooling wrote.</summary>
internal static class MemoryCommands
{
    private const int Success = 0;
    private const int UsageError = 2;
    private const int DefaultTop = 20;

    private static readonly string[] Flags = [];

    public static int Run(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            PrintHelp(Console.Error);

            return UsageError;
        }

        switch (args[0])
        {
            case "census":
                return RunCensus(new CommandArguments(args.Skip(1).ToList(), Flags));
            case "help":
                PrintHelp(Console.Out);

                return Success;
            default:
                PrintHelp(Console.Error);

                return UsageError;
        }
    }

    private static int RunCensus(CommandArguments arguments)
    {
        if (arguments.Positionals.Count != 1 || !File.Exists(arguments.Positionals[0]))
        {
            Console.Error.WriteLine("usage: fivestar memory census <file> [--top <n>]");

            return UsageError;
        }

        using var reader = new StreamReader(arguments.Positionals[0]);
        var census = CensusFile.Read(reader);
        new CensusReport(census).Write(Console.Out, (int)arguments.LongOption("--top", DefaultTop));

        return Success;
    }

    private static void PrintHelp(TextWriter output)
    {
        output.WriteLine("fivestar memory <command>");
        output.WriteLine("  census <file> [--top <n>]  a loader memory census (--memory-census): bytes per use (CPU to GPU, GPU only,");
        output.WriteLine("                             read by the CPU, reads unknown), the largest allocations with their blocks by use");
        output.WriteLine("                             and counts, and the blocks leading each counter (20)");
    }
}
