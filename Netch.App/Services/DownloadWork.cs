using Netch.App.Helpers;
using Netch.Services;
using Netch.Utils;
using static Netch.App.Helpers.Ui;

namespace Netch.App.Services;

// The transfer is disposed after completion. Read live progress only while it is active.
internal sealed class DownloadWork
{
    public DownloadTransfer? Transfer { get; init; }
    public string? Archive { get; init; }
    public int RuleTotal { get; init; }
    public int RuleCompleted { get; set; }
    public string? RuleName { get; set; }
    public bool Writing { get; set; }
    public bool Finished { get; set; }
    public bool Cancelled { get; set; }
    public string? Error { get; set; }
    public Func<Task>? Retry { get; set; }

    public string Name => Transfer?.Core?.Name ?? (Transfer?.PacPreset is { } preset
        ? $"PAC · {PacRuleService.GetFileName(preset)}"
        : Transfer != null ? "Netch" : RuleTotal > 0 ? T("Mode rules", "模式规则") : T("Check updates", "检查更新"));
}

internal readonly record struct TransferDisplay(bool Paused, string Stage, string Percent, string Label, string Description)
{
    public static TransferDisplay Read(DownloadTransfer transfer, TransferProgress progress)
    {
        var paused = progress.Stage == TransferStage.Downloading && transfer.IsPaused;
        var stage = transfer.Token.IsCancellationRequested ? i18N.Translate("Cancelling…")
            : paused ? i18N.Translate("Download paused") : Downloads.StageLabel(progress.Stage);
        var percent = progress.Percent >= 0 ? $"{Math.Floor(progress.Percent)}%" : "";
        var speed = progress.BytesPerSecond > 0 && !paused ? Format.Rate(progress.BytesPerSecond) : "";
        var item = progress.Detail == null ? "" : Path.GetFileName(progress.Detail);
        var amount = progress.CountsFiles && progress.Total is { } files
            ? TF("{0}/{1} files", "{0}/{1} 个文件", progress.Completed, files)
            : progress.Total is { } bytes ? $"{Format.Bytes((ulong)progress.Completed)} / {Format.Bytes((ulong)bytes)}"
            : progress.Stage == TransferStage.Downloading ? Format.Bytes((ulong)progress.Completed) : "";
        var label = string.Join(" · ", new[] { stage, percent, speed, item }.Where(value => value.Length > 0));
        var description = string.Join(" · ", new[] { stage, percent, amount, speed, progress.Detail }
            .Where(value => !string.IsNullOrEmpty(value)));
        return new(paused, stage, percent, label, description);
    }
}
