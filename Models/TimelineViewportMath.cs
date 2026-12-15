namespace SnippingToolPlus.Models;

public readonly record struct TrimTimelineLayout(
    double LeftHandleLeft,
    bool LeftHandleVisible,
    double RightHandleLeft,
    bool RightHandleVisible,
    double LeftDimWidth,
    bool LeftDimVisible,
    double RightDimLeft,
    double RightDimWidth,
    bool RightDimVisible,
    double RailLeft,
    double RailWidth,
    bool RailVisible,
    double PlayheadLeft,
    bool PlayheadVisible,
    double FilmstripLeft,
    double FilmstripWidth,
    double ScrollThumbLeft,
    double ScrollThumbWidth,
    double MiniTrimLeft,
    double MiniTrimWidth);

/// <summary>
/// Pure coordinate, zoom/pan viewport, trim-bounds clamping, and clipped layout math
/// for the interactive Trim timeline.
/// </summary>
public static class TimelineViewportMath
{
    public const double MinZoomSnapThreshold = 1.02;
    public const double ZoomWheelBase = 1.25;

    public static double MaxZoom(int totalFrames)
    {
        if (totalFrames <= 10) return 1.0;
        return Math.Clamp((totalFrames - 1) / 8.0, 1.0, 200.0);
    }

    public static (double Zoom, double ViewStart) ClampViewport(double zoom, double viewStart, int totalFrames)
    {
        double maxZ = MaxZoom(totalFrames);
        double z = double.IsFinite(zoom) ? Math.Clamp(zoom, 1.0, maxZ) : 1.0;
        if (z < MinZoomSnapThreshold) z = 1.0;

        double span = 1.0 / z;
        double maxStart = Math.Max(0.0, 1.0 - span);
        double vs = double.IsFinite(viewStart) ? Math.Clamp(viewStart, 0.0, maxStart) : 0.0;
        return (z, vs);
    }

    public static (double Zoom, double ViewStart) ZoomAtPixel(
        double currentZoom,
        double currentViewStart,
        int totalFrames,
        double containerWidth,
        double pad,
        double mouseX,
        double wheelDelta)
    {
        var (z, vs) = ClampViewport(currentZoom, currentViewStart, totalFrames);
        double maxZ = MaxZoom(totalFrames);
        if (maxZ <= 1.0 || containerWidth <= pad * 2.0) return (1.0, 0.0);

        double trackW = Math.Max(1.0, containerWidth - pad * 2.0);
        double anchorLocal = Math.Clamp((mouseX - pad) / trackW, 0.0, 1.0);
        double oldSpan = 1.0 / z;
        double anchorU = vs + anchorLocal * oldSpan;

        double factor = Math.Pow(ZoomWheelBase, wheelDelta / 120.0);
        double newZoom = Math.Clamp(z * factor, 1.0, maxZ);
        if (newZoom < MinZoomSnapThreshold) newZoom = 1.0;

        double newSpan = 1.0 / newZoom;
        double newStart = Math.Clamp(anchorU - anchorLocal * newSpan, 0.0, Math.Max(0.0, 1.0 - newSpan));
        return (newZoom, newStart);
    }

    public static double PanByWheel(double zoom, double viewStart, int totalFrames, double wheelDelta)
    {
        var (z, vs) = ClampViewport(zoom, viewStart, totalFrames);
        if (z <= 1.0) return 0.0;
        double span = 1.0 / z;
        double deltaU = -(wheelDelta / 120.0) * span * 0.15;
        return Math.Clamp(vs + deltaU, 0.0, Math.Max(0.0, 1.0 - span));
    }

    public static double PanByPixels(double zoom, double viewStart, int totalFrames, double containerWidth, double pad, double deltaPixels)
    {
        var (z, vs) = ClampViewport(zoom, viewStart, totalFrames);
        if (z <= 1.0) return 0.0;
        double trackW = Math.Max(1.0, containerWidth - pad * 2.0);
        double span = 1.0 / z;
        double deltaU = -(deltaPixels / trackW) * span;
        return Math.Clamp(vs + deltaU, 0.0, Math.Max(0.0, 1.0 - span));
    }

    public static double EnsureFrameVisible(double zoom, double viewStart, int frame, int totalFrames, double leadMarginFrac = 0.08)
    {
        var (z, vs) = ClampViewport(zoom, viewStart, totalFrames);
        if (z <= 1.0 || totalFrames <= 1) return 0.0;

        double span = 1.0 / z;
        double u = Math.Clamp(frame / (double)(totalFrames - 1), 0.0, 1.0);
        double ve = vs + span;

        if (u < vs)
            return Math.Clamp(u - span * leadMarginFrac, 0.0, Math.Max(0.0, 1.0 - span));
        if (u > ve)
            return Math.Clamp(u - span * (1.0 - leadMarginFrac), 0.0, Math.Max(0.0, 1.0 - span));
        return vs;
    }

    public static double FrameToX(int frame, int totalFrames, double containerWidth, double pad, double zoom, double viewStart)
    {
        if (totalFrames <= 1) return pad;
        var (z, vs) = ClampViewport(zoom, viewStart, totalFrames);
        double trackW = Math.Max(1.0, containerWidth - pad * 2.0);
        double u = Math.Clamp(frame / (double)(totalFrames - 1), 0.0, 1.0);
        double span = 1.0 / z;
        return pad + ((u - vs) / span) * trackW;
    }

    public static int XToFrame(double x, int totalFrames, double containerWidth, double pad, double zoom, double viewStart)
    {
        if (totalFrames <= 1) return 0;
        var (z, vs) = ClampViewport(zoom, viewStart, totalFrames);
        double trackW = Math.Max(1.0, containerWidth - pad * 2.0);
        double span = 1.0 / z;
        double localFrac = (x - pad) / trackW;
        double u = Math.Clamp(vs + localFrac * span, 0.0, 1.0);
        return (int)Math.Round(u * (totalFrames - 1));
    }

    public static int ClampPlayheadFrame(int frame, bool isTrimMode, int trimStartFrame, int trimEndFrame, int totalFrames)
    {
        int maxFrame = Math.Max(0, totalFrames - 1);
        if (!isTrimMode)
            return Math.Clamp(frame, 0, maxFrame);

        int lo = Math.Clamp(trimStartFrame, 0, maxFrame);
        int hi = Math.Clamp(trimEndFrame, lo, maxFrame);
        return Math.Clamp(frame, lo, hi);
    }

    /// <summary>
    /// Updates trim start without pulling the playhead toward the handle.
    /// The playhead only moves if the new start boundary passes it.
    /// </summary>
    public static (int TrimStart, int Playhead) ApplyTrimStartChange(int requestedStart, int currentEnd, int currentPlayhead, int totalFrames)
    {
        int maxFrame = Math.Max(0, totalFrames - 1);
        int end = Math.Clamp(currentEnd, 0, maxFrame);
        int maxStart = Math.Max(0, end - 1);
        int newStart = Math.Clamp(requestedStart, 0, maxStart);
        int newPlayhead = Math.Clamp(currentPlayhead, newStart, end);
        return (newStart, newPlayhead);
    }

    /// <summary>
    /// Updates trim end without pulling the playhead toward the handle.
    /// The playhead only moves if the new end boundary passes it.
    /// </summary>
    public static (int TrimEnd, int Playhead) ApplyTrimEndChange(int requestedEnd, int currentStart, int currentPlayhead, int totalFrames)
    {
        int maxFrame = Math.Max(0, totalFrames - 1);
        int start = Math.Clamp(currentStart, 0, maxFrame);
        int minEnd = Math.Min(start + 1, maxFrame);
        int newEnd = Math.Clamp(requestedEnd, minEnd, maxFrame);
        int newPlayhead = Math.Clamp(currentPlayhead, start, newEnd);
        return (newEnd, newPlayhead);
    }

    public static TrimTimelineLayout ComputeTrimLayout(
        double containerWidth,
        double overviewWidth,
        double handleWidth,
        int trimStartFrame,
        int trimEndFrame,
        int currentFrame,
        int totalFrames,
        double zoom,
        double viewStart)
    {
        double w = Math.Max(1.0, containerWidth);
        double ovW = Math.Max(1.0, overviewWidth);
        var (z, vs) = ClampViewport(zoom, viewStart, totalFrames);
        double span = 1.0 / z;

        double leftX = FrameToX(trimStartFrame, totalFrames, w, handleWidth, z, vs);
        double rightX = FrameToX(trimEndFrame, totalFrames, w, handleWidth, z, vs);
        double playX = FrameToX(currentFrame, totalFrames, w, handleWidth, z, vs);

        double leftHandleLeft = leftX - handleWidth;
        bool leftHandleVisible = leftX > 0.0 && leftHandleLeft < w;

        double rightHandleLeft = rightX;
        bool rightHandleVisible = rightHandleLeft < w && (rightHandleLeft + handleWidth) > 0.0;

        double leftDimWidth = Math.Clamp(leftHandleLeft, 0.0, w);
        bool leftDimVisible = leftDimWidth > 0.5;

        double rightDimLeft = Math.Clamp(rightHandleLeft + handleWidth, 0.0, w);
        double rightDimWidth = Math.Max(0.0, w - rightDimLeft);
        bool rightDimVisible = rightDimWidth > 0.5;

        double railLeft = Math.Clamp(leftX, 0.0, w);
        double railRight = Math.Clamp(rightX, 0.0, w);
        double railWidth = Math.Max(0.0, railRight - railLeft);
        bool railVisible = railWidth > 0.5;

        double playheadLeft = playX - 1.0;
        bool playheadVisible = playX >= -2.0 && playX <= w + 2.0;

        double trackW = Math.Max(1.0, w - handleWidth * 2.0);
        double filmstripW = z <= 1.0 ? w : trackW * z;
        double filmstripLeft = z <= 1.0 ? 0.0 : handleWidth - vs * filmstripW;

        double thumbW = Math.Clamp(span * ovW, 18.0, ovW);
        double thumbMaxLeft = Math.Max(0.0, ovW - thumbW);
        double scrollThumbLeft = (1.0 - span) > 1e-9
            ? Math.Clamp((vs / (1.0 - span)) * thumbMaxLeft, 0.0, thumbMaxLeft)
            : 0.0;

        double startU = totalFrames > 1 ? Math.Clamp(trimStartFrame / (double)(totalFrames - 1), 0.0, 1.0) : 0.0;
        double endU = totalFrames > 1 ? Math.Clamp(trimEndFrame / (double)(totalFrames - 1), startU, 1.0) : 1.0;
        double miniTrimLeft = startU * ovW;
        double miniTrimWidth = Math.Max(2.0, (endU - startU) * ovW);

        return new TrimTimelineLayout(
            LeftHandleLeft: leftHandleLeft,
            LeftHandleVisible: leftHandleVisible,
            RightHandleLeft: rightHandleLeft,
            RightHandleVisible: rightHandleVisible,
            LeftDimWidth: leftDimWidth,
            LeftDimVisible: leftDimVisible,
            RightDimLeft: rightDimLeft,
            RightDimWidth: rightDimWidth,
            RightDimVisible: rightDimVisible,
            RailLeft: railLeft,
            RailWidth: railWidth,
            RailVisible: railVisible,
            PlayheadLeft: playheadLeft,
            PlayheadVisible: playheadVisible,
            FilmstripLeft: filmstripLeft,
            FilmstripWidth: filmstripW,
            ScrollThumbLeft: scrollThumbLeft,
            ScrollThumbWidth: thumbW,
            MiniTrimLeft: miniTrimLeft,
            MiniTrimWidth: miniTrimWidth);
    }
}
