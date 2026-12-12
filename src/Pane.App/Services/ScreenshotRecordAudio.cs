using System.Diagnostics;
using System.Runtime.InteropServices;
using Pane.Contracts;
using Pane.Settings;
using static Pane.Services.ScreenshotRecordNative;

namespace Pane.Services;

internal interface IRecordAudioInput : IDisposable
{
    bool Collect();
    void Mix(int[] sum, long wallFrame, int count);
}

internal sealed class WasapiRecordInput(nint input) : IRecordAudioInput
{
    internal static IRecordAudioInput? Open(bool microphone) =>
        PaneRecordAudioOpen(microphone, out var handle) < 0 ? null : new WasapiRecordInput(handle);
    public bool Collect() => PaneRecordAudioCollect(input) >= 0;
    public void Mix(int[] sum, long wallFrame, int count) => PaneRecordAudioMix(input, sum, wallFrame, count);
    public void Dispose()
    {
        if (input != 0) PaneRecordAudioClose(input);
        input = 0;
    }
}

internal sealed class RecordAudio(RecordSettings settings, Func<bool,IRecordAudioInput?> open,
    Action<RecordingNote> notify) : IDisposable
{
    const int Rate = 48000, Block = 1024;
    readonly int[] sum = new int[Block * 2];
    readonly short[] pcm = new short[Block * 2];
    IRecordAudioInput? system, microphone;
    long written;

    // 下列时间段与录像时钟共用会话锁。即使两次点暂停之间工作线程没有醒来，也保留两个边界。
    readonly Queue<(long Origin, long End)> closed = new();
    long? origin;
    static long Frame(TimeSpan time) => time.Ticks * Rate / TimeSpan.TicksPerSecond;
    static long WallFrame() {
        long stamp = Stopwatch.GetTimestamp(), freq = Stopwatch.Frequency;
        return stamp / freq * Rate + stamp % freq * Rate / freq;
    }
    internal void Resume(TimeSpan elapsed) => origin = WallFrame() - Frame(elapsed);
    internal void Pause(TimeSpan elapsed)
    {
        if (origin is long start) closed.Enqueue((start, Frame(elapsed)));
        origin = null;
    }
    internal bool NextSpan(TimeSpan elapsed, bool final, out long start, out long end, out bool last)
    {
        // 给共享设备的最近几个包留到达时间；收尾时准确补到视频末端。
        long limit = Frame(elapsed), ready = WallFrame() - Rate / 12;
        last = false;
        while (closed.TryPeek(out var segment)) {
            start = segment.Origin;
            end = Math.Min(limit, segment.End);
            if (written >= end) { closed.Dequeue(); continue; }
            if (!final) end = Math.Min(end, ready - start);
            last = end < segment.End;
            return end > written;
        }
        last = true;
        start = origin.GetValueOrDefault();
        end = final ? limit : Math.Min(limit, ready - start);
        return origin.HasValue && end > written;
    }

    // 以下只在录制线程调用。输入失效后释放该设备，后续各块自然保留静音。
    internal void Open()
    {
        if (settings.SystemAudio && (system = open(false)) == null) notify(RecordingNote.SystemAudioUnavailable);
        if (settings.Microphone && (microphone = open(true)) == null) notify(RecordingNote.MicrophoneUnavailable);
    }
    internal void Collect()
    {
        Collect(ref system, RecordingNote.SystemAudioUnavailable);
        Collect(ref microphone, RecordingNote.MicrophoneUnavailable);
    }
    void Collect(ref IRecordAudioInput? input, RecordingNote note)
    {
        if (input == null || input.Collect()) return;
        input.Dispose();
        input = null;
        notify(note);
    }
    internal void Write(nint encoder, long start, long end)
    {
        while (written < end) {
            int count = (int)Math.Min(Block, end - written);
            Array.Clear(sum, 0, count * 2);
            system?.Mix(sum, start + written, count);
            microphone?.Mix(sum, start + written, count);
            for (int i = 0; i < count * 2; i++)
                pcm[i] = (short)Math.Clamp(sum[i], short.MinValue, short.MaxValue);
            Marshal.ThrowExceptionForHR(PaneRecordWriteAudio(encoder, pcm, count, written));
            written += count;
        }
    }
    public void Dispose() {
        system?.Dispose(); system = null;
        microphone?.Dispose(); microphone = null;
    }
}
