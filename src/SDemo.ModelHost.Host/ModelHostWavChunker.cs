namespace SDemo.ModelHost.Host;

internal sealed record WavWindow(int StartMs, int EndMs, byte[] Pcm);

/// <summary>长音频按静音切口切成 8–30 秒窗口（无静音则 30 秒硬切），供异步转写逐窗口取消/报进度。</summary>
internal static class ModelHostWavChunker
{
    private const int BytesPerMs = 32;
    private const int FrameMs = 20;
    private const int FrameBytes = FrameMs * BytesPerMs;
    private const int MinWindowMs = 8_000;
    private const int MaxWindowMs = 30_000;
    private const int MinSilenceMs = 400;
    private const double SilenceThreshold = 300;

    public static IReadOnlyList<WavWindow> Split(byte[] pcm)
    {
        var totalMs = pcm.Length / BytesPerMs;
        if (totalMs <= MaxWindowMs)
        {
            return [new WavWindow(0, totalMs, pcm)];
        }

        var windows = new List<WavWindow>();
        var startByte = 0;
        var lastSilenceEnd = -1;
        var silenceRun = 0;
        var offset = 0;
        for (; offset + FrameBytes <= pcm.Length; offset += FrameBytes)
        {
            var average = FrameAverage(pcm, offset, FrameBytes);
            var silent = average < SilenceThreshold;
            if (silent)
            {
                silenceRun += FrameMs;
                if (silenceRun >= MinSilenceMs)
                {
                    lastSilenceEnd = offset + FrameBytes;
                }
            }
            else
            {
                silenceRun = 0;
            }

            var durationMs = (offset + FrameBytes - startByte) / BytesPerMs;
            if (durationMs >= MinWindowMs && lastSilenceEnd > startByte && !silent)
            {
                AddWindow(windows, pcm, startByte, lastSilenceEnd);
                startByte = lastSilenceEnd;
                lastSilenceEnd = -1;
            }
            else if (durationMs >= MaxWindowMs)
            {
                var cut = lastSilenceEnd > startByte + MinWindowMs * BytesPerMs
                    ? lastSilenceEnd
                    : offset + FrameBytes;
                AddWindow(windows, pcm, startByte, cut);
                startByte = cut;
                lastSilenceEnd = -1;
            }
        }

        if (startByte < pcm.Length)
        {
            AddWindow(windows, pcm, startByte, pcm.Length);
        }

        return windows.Count == 0 ? [new WavWindow(0, totalMs, pcm)] : windows;
    }

    private static void AddWindow(List<WavWindow> windows, byte[] pcm, int startByte, int endByte)
    {
        var length = Math.Max(0, Math.Min(pcm.Length, endByte) - startByte);
        if (length <= 0)
        {
            return;
        }

        var slice = pcm.AsSpan(startByte, length).ToArray();
        windows.Add(new WavWindow(startByte / BytesPerMs, (startByte + length) / BytesPerMs, slice));
    }

    private static double FrameAverage(byte[] pcm, int offset, int bytes)
    {
        long sum = 0;
        var count = bytes / 2;
        for (var i = 0; i < count; i++)
        {
            sum += Math.Abs((int)BitConverter.ToInt16(pcm, offset + i * 2));
        }

        return count == 0 ? 0 : sum / (double)count;
    }
}
