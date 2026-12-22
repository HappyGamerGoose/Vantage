// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/ScreenshotDiff.cs
//
// How much of the screen changed between two frames.

namespace Vantage.Services.Agent;

public sealed record ScreenshotDiff(
    double TotalChangeRatio,
    int ChangedPixelCount,
    int TotalSamples,
    double LargestHeatRegionSize,
    string HotRegionSummary,
    TimeSpan DecodeTime)
{
    public bool IsSignificant(double threshold = 0.01) =>
        TotalChangeRatio >= threshold || LargestHeatRegionSize >= 0.05;
}
