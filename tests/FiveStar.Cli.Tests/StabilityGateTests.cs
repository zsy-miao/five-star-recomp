// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Formats.Images;
using Xunit;

namespace FiveStar.Cli.Tests;

/// <summary><c>fivestar stability</c>: a capture folder passes only with still frames and every hard row at 0.</summary>
public sealed class StabilityGateTests : IDisposable
{
    private const int Width = 96;
    private const int Height = 48;
    private const int Frames = 10;
    private const int FirstPresent = 1650;
    private const int FlashFrame = 5;
    private const int Pass = 0;
    private const int Fail = 1;
    private const byte Grey = 0x60;
    private const byte White = 0xFF;

    /// <summary>The flickering square, in pixels: the second block of the first row at 24-pixel blocks.</summary>
    private const int FlickerLeft = 24;
    private const int FlickerSize = 24;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"stability-{Guid.NewGuid():N}");

    public StabilityGateTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void A_run_of_still_frames_passes_and_a_block_that_flickers_fails_its_hot_blocks_unless_masked()
    {
        string still = WriteRun("still", _ => false);
        string flickering = WriteRun("flickering", frame => frame % 2 == 1);
        string mask = Path.Combine(_folder, "mask.txt");
        File.WriteAllLines(mask, ["# the square that flickers", $"{FlickerLeft} 0 {FlickerSize} {FlickerSize}"]);

        Assert.Equal(Pass, StabilityCommands.Run([still, "--max-hot", "0", "--skip", "0"]));
        Assert.Equal(Fail, StabilityCommands.Run([flickering, "--max-hot", "0", "--skip", "0"]));
        Assert.Equal(Pass, StabilityCommands.Run([flickering, "--max-hot", "0", "--skip", "0", "--mask", mask, "--max-one-frame", "255"]));

        // The mask leaves the square out of the hot blocks, not out of what shows for one frame only.
        Assert.Equal(Fail, StabilityCommands.Run([flickering, "--max-hot", "0", "--skip", "0", "--mask", mask]));

        // A moving scene is judged against a baseline run of the same scene, not frame to frame.
        Assert.Equal(Pass, StabilityCommands.Run([flickering, "--max-hot-moving", "0", "--baseline", flickering]));
        Assert.Equal(Fail, StabilityCommands.Run([flickering, "--max-hot-moving", "0", "--baseline", still, "--window", "0"]));
        Assert.Equal(Pass, StabilityCommands.Run([flickering, "--max-hot", "0", "--moving", "1"]));
    }

    [Fact]
    public void A_block_that_changes_for_one_frame_fails_though_few_blocks_are_hot_and_one_that_stays_changed_passes()
    {
        string flash = WriteRun("flash", frame => frame == FlashFrame);
        string change = WriteRun("change", frame => frame >= FlashFrame);

        Assert.Equal(Fail, StabilityCommands.Run([flash, "--max-hot", "1", "--skip", "0"]));
        Assert.Equal(Pass, StabilityCommands.Run([change, "--max-hot", "1", "--skip", "0"]));
        Assert.Equal(Pass, StabilityCommands.Run([flash, "--max-hot", "1", "--skip", "0", "--max-one-frame", "255"]));
    }

    [Fact]
    public void A_hard_row_above_zero_or_a_boot_that_did_not_end_fails_over_still_frames()
    {
        string folder = WriteRun("rows", _ => false);
        string report = Path.Combine(folder, "stability.json");
        const string Rows = """
            "rows": [
              { "invariant": "I1", "name": "by the timeout", "hard": true, "count": TIMEOUTS },
              { "invariant": "I6", "name": "cpu timestamps", "hard": true, "count": null },
              { "invariant": "I9", "name": "draws for a stand-in", "hard": false, "count": 470461 }
            ]
            """;

        File.WriteAllText(report, $$"""{ "version": 1, "ended": true, "presents": 1700, {{Rows.Replace("TIMEOUTS", "0")}} }""");
        Assert.Equal(Pass, StabilityCommands.Run([folder]));

        File.WriteAllText(report, $$"""{ "version": 1, "ended": true, "presents": 1700, {{Rows.Replace("TIMEOUTS", "2")}} }""");
        Assert.Equal(Fail, StabilityCommands.Run([folder]));
        Assert.Equal(Pass, StabilityCommands.Run([folder, "--allow", "I1"]));

        // The option may be repeated or hold a list: every invariant named counts.
        Assert.Equal(Pass, StabilityCommands.Run([folder, "--allow", "I1", "--allow", "I6"]));
        Assert.Equal(Pass, StabilityCommands.Run([folder, "--allow", "I6,I1"]));
        Assert.Equal(Fail, StabilityCommands.Run([folder, "--allow", "I6"]));

        File.WriteAllText(report, $$"""{ "version": 1, "ended": false, "presents": 900, {{Rows.Replace("TIMEOUTS", "0")}} }""");
        Assert.Equal(Fail, StabilityCommands.Run([folder]));
    }

    /// <summary>A folder of consecutive presents of a grey frame; one square is white in the frames <paramref name="white"/> names.</summary>
    private string WriteRun(string name, Func<int, bool> white)
    {
        string folder = Path.Combine(_folder, name);
        Directory.CreateDirectory(folder);

        for (int frame = 0; frame < Frames; frame++)
        {
            byte[] pixels = new byte[Width * Height * sizeof(uint)];
            Array.Fill(pixels, Grey);

            if (white(frame))
            {
                for (int y = 0; y < FlickerSize; y++)
                {
                    pixels.AsSpan(((y * Width) + FlickerLeft) * sizeof(uint), FlickerSize * sizeof(uint)).Fill(White);
                }
            }

            PngWriter.Write(Path.Combine(folder, $"present-{FirstPresent + frame}.png"), Width, Height, pixels);
        }

        return folder;
    }
}
