namespace MoliRec;

/// <summary>帧采集后端统一接口（Windows.Graphics.Capture 标准后端 / DXGI 桌面复制兼容后端）。</summary>
public interface IFrameCapturer : IDisposable
{
    int OutputWidth { get; }
    int OutputHeight { get; }
    void Start(MonitorInfo? monitor, IntPtr windowHwnd, IntRect? crop, bool captureCursor);
    /// <summary>取最新一帧写入 dest（DXGI 后端可直接交换缓冲引用以避免大块拷贝）；有新帧返回 true。</summary>
    bool TryGrabFrame(ref byte[] dest);
}
