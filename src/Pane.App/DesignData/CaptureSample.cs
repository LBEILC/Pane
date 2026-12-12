// 长截图与录屏的设计预览假数据（设计负责人，2026-12-02，PANE-29，只在演示模式、PANE_DESIGN_CAPTURE=1 时用）。
// 不采集屏幕、不写文件：长截图给一张画出来的「文档」预览和两条拼缝；录制停在固定的时长和大小（截图核对要稳定）。
// PANE_DESIGN_LONGSHOT 选长截图状态（ready / stitch / auto / mismatch / limit / big），PANE_DESIGN_LONGSHOT_DIR 选拼接方向（down / up / right / left，任务 185，默认 down；ready 时总是 down），
// PANE_DESIGN_RECORDING 选录制状态（countdown / recording / paused）。
using Pane.Contracts;
using Pane.Settings;

namespace Pane.DesignData;

sealed class LongShotSample : ILongShot
{
    readonly ScreenshotImage page, sheet;
    readonly ScreenRect area;
    readonly LongShotDirection direction;
    LongShotStatus status;
    bool auto;

    public LongShotSample(ScreenRect area, int previewWidth, int previewHeight, int stripWidth, int stripHeight)
    {
        this.area = area;
        page = Page(previewWidth, previewHeight);
        sheet = Sheet(stripWidth, stripHeight);
        direction = Environment.GetEnvironmentVariable("PANE_DESIGN_LONGSHOT_DIR") switch
        {
            "up" => LongShotDirection.Up, "right" => LongShotDirection.Right, "left" => LongShotDirection.Left, _ => LongShotDirection.Down,
        };
        status = Environment.GetEnvironmentVariable("PANE_DESIGN_LONGSHOT") switch
        {
            "ready" => LongShotStatus.Ready, "auto" => LongShotStatus.AutoScrolling, "mismatch" => LongShotStatus.Mismatch,
            "limit" or "big" => LongShotStatus.Limit, _ => LongShotStatus.Stitching,
        };
        auto = status == LongShotStatus.AutoScrolling;
    }

    public LongShotProgress Progress
    {
        get
        {
            bool ready = status == LongShotStatus.Ready, big = Environment.GetEnvironmentVariable("PANE_DESIGN_LONGSHOT") is "limit" or "big";
            var dir = ready ? LongShotDirection.Down : direction;
            bool horizontal = dir is LongShotDirection.Left or LongShotDirection.Right;
            var preview = horizontal ? sheet : page;
            int length = horizontal ? preview.Width : preview.Height;
            int width = horizontal && !ready ? (big ? LongShotLimits.MaxExtent : area.Width * 3 + 212) : area.Width;
            int height = horizontal ? area.Height : ready ? area.Height : big ? LongShotLimits.MaxExtent : area.Height * 4 + 312;
            // 拼缝离最新一端 18% 和 53%（新写入那一截的边上一条）
            bool newestFirst = dir is LongShotDirection.Up or LongShotDirection.Left;
            int[] seams = ready ? [] : newestFirst ? [(int)(length * 0.18), (int)(length * 0.53)] : [(int)(length * 0.47), (int)(length * 0.82)];
            return new LongShotProgress(status, width, height, preview, seams, ready ? 0 : (int)(length * 0.18),
                FixedTop: horizontal ? 0 : (int)(area.Height * 0.06), Direction: dir);
        }
    }

    public event EventHandler<LongShotProgress>? Changed;
    public event EventHandler? FinishRequested { add { } remove { } }
    public event EventHandler? CancelRequested { add { } remove { } }

    public bool AutoScroll
    {
        get => auto;
        set
        {
            auto = value;
            status = value ? LongShotStatus.AutoScrolling : LongShotStatus.AutoPaused;
            Changed?.Invoke(this, Progress);
        }
    }

    public Task<ScreenshotImage> ComposeAsync(CancellationToken cancellationToken) => Task.FromResult(direction is LongShotDirection.Left or LongShotDirection.Right ? sheet : page);
    public Task<string> SaveAsync(string? folder, CancellationToken cancellationToken) => Task.FromResult(@"C:\Users\你\Pictures\Pane 截图\Pane 截图 2026-12-02 103015.png");   // 不翻译：演示数据
    public void Dispose() { }

    /// <summary>白底、左边一列灰色「文字行」的示意页面（BGRA）。</summary>
    static ScreenshotImage Page(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var pixels = new byte[width * height * 4];
        int margin = Math.Max(4, width / 16), line = Math.Max(6, height / 46);
        for (int y = 0; y < height; y++)
        {
            int row = y / line, inRow = y % line;
            bool text = inRow >= line / 3 && inRow < line * 2 / 3 && row % 7 != 6;
            int textEnd = width - margin - (row * 37 % 5) * width / 9;
            for (int x = 0; x < width; x++)
            {
                byte v = text && x >= margin && x < textEnd ? (byte)0xD9 : (byte)0xFF;
                int i = (y * width + x) * 4;
                pixels[i] = v; pixels[i + 1] = v; pixels[i + 2] = (byte)(v == 0xFF ? 0xFF : 0xD3); pixels[i + 3] = 0xFF;
            }
        }
        return new ScreenshotImage(width, height, pixels);
    }

    /// <summary>横向长截图的示意（任务 185）：白底表格，表头一行浅灰、竖线分列、每格一段灰色「文字」（BGRA）。</summary>
    static ScreenshotImage Sheet(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var pixels = new byte[width * height * 4];
        int column = Math.Max(16, height * 2 / 3), row = Math.Max(8, height / 7), pad = Math.Max(2, column / 10);
        for (int y = 0; y < height; y++)
        {
            int r = y / row, inRow = y % row;
            for (int x = 0; x < width; x++)
            {
                int c = x / column, inCol = x % column;
                int textEnd = column - pad - (r * 3 + c * 5) % 4 * column / 8;
                bool grid = inCol == 0 || inRow == 0;
                bool text = inRow >= row / 3 && inRow < row * 2 / 3 && inCol >= pad && inCol < textEnd;
                byte v = grid ? (byte)0xE3 : text ? (byte)0xD9 : r == 0 ? (byte)0xF4 : (byte)0xFF;
                int i = (y * width + x) * 4;
                pixels[i] = v; pixels[i + 1] = v; pixels[i + 2] = (byte)(text ? 0xD3 : v); pixels[i + 3] = 0xFF;
            }
        }
        return new ScreenshotImage(width, height, pixels);
    }
}

sealed class RecordingSample(ScreenRect area, RecordSettings options) : IScreenRecording
{
    RecordingStatus status = Environment.GetEnvironmentVariable("PANE_DESIGN_RECORDING") switch
    {
        "countdown" => RecordingStatus.Countdown, "paused" => RecordingStatus.Paused, _ => RecordingStatus.Recording,
    };

    /// <summary>结果卡片的封面（设计预览用选区的冻结画面）。</summary>
    public ScreenshotImage? Poster { get; init; }

    public RecordingProgress Progress => new(status, 3, TimeSpan.FromSeconds(8), 4_400_000, area);
    public event EventHandler<RecordingProgress>? Changed;
    public event EventHandler? CancelRequested { add { } remove { } }

    public void Pause() { if (status == RecordingStatus.Recording) { status = RecordingStatus.Paused; Changed?.Invoke(this, Progress); } }
    public void Resume() { if (status == RecordingStatus.Paused) { status = RecordingStatus.Recording; Changed?.Invoke(this, Progress); } }

    public async Task<RecordingResult> StopAsync(CancellationToken cancellationToken)
    {
        status = RecordingStatus.Saving;
        await Task.Delay(600, cancellationToken);
        status = RecordingStatus.Saved;
        bool gif = options.Format == RecordFormat.Gif;
        var name = gif ? "Pane 录屏 2026-12-02 103015.gif" : "Pane 录屏 2026-12-02 103015.mp4";   // 不翻译：演示数据
        return new RecordingResult(@"C:\Users\你\Videos\Pane 录屏\" + name, options.Format, TimeSpan.FromSeconds(8), 4_400_000, area.Width, area.Height, Poster);
    }

    public void Dispose() { }
}
