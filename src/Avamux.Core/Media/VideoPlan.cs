using System.Globalization;

namespace Avamux.Core.Media;

/// <summary>
/// How a video of a length asked for ("length": seconds) is made with a model's limits, which a preset or its option
/// gives as settings:
/// <list type="bullet">
/// <item><c>fps</c>: the model's frame rate (Wan 2.2 A14B 16, TI2V-5B and LTX 24).</item>
/// <item><c>frame-step</c>: frame counts it takes are step × n + 1 (Wan 4, LTX 8).</item>
/// <item><c>max-frames</c>: the longest clip it makes well in one go (Wan A14B 81, LTX 241); none: no limit.</item>
/// <item><c>min-fps</c>: the lowest frame rate a clip may be made at to fit more seconds into one clip (default: fps, never lower).</item>
/// <item><c>extend</c>: no: never more than one clip (the length is cut to what one clip holds); default yes: longer
/// videos are clips that each start from the last frame of the one before (on the image-to-video workload, when the
/// preset has one), joined.</item>
/// <item><c>max-length</c>: seconds a video may be at most (default 60).</item>
/// </list>
/// </summary>
/// <param name="Fps">The frame rate each clip is made (and played) at.</param>
/// <param name="ClipFrames">Frames of each clip but the last.</param>
/// <param name="LastClipFrames">Frames of the last clip (the only one when <see cref="Clips"/> is 1).</param>
/// <param name="Note">What was changed to fit (null: made as asked).</param>
public sealed record VideoPlan(int Fps, int ClipFrames, int Clips, int LastClipFrames, string? Note)
{
    /// <summary>Frames of the whole video: each clip after the first repeats the frame it starts from, which is dropped.</summary>
    public int TotalFrames => Clips == 1 ? LastClipFrames : ClipFrames + (Clips - 2) * (ClipFrames - 1) + (LastClipFrames - 1);

    public double Seconds => (double)TotalFrames / Fps;

    /// <summary>The plan for the settings' length; null when no length is asked for (the frames setting decides).</summary>
    public static VideoPlan? Make(IReadOnlyDictionary<string, string> s)
    {
        if (D(s, "length") is not { } length || length <= 0) return null;
        var fps = Math.Max(1, I(s, "fps") ?? 16);
        var step = Math.Max(1, I(s, "frame-step") ?? 4);
        var max = I(s, "max-frames") is { } m && m > step ? m : (int?)null;
        var minFps = Math.Clamp(I(s, "min-fps") ?? fps, 1, fps);
        var extend = !(S(s, "extend") is { } e && e.ToLowerInvariant() is "no" or "off" or "false");
        var maxLength = D(s, "max-length") is { } ml && ml > 0 ? ml : 60;
        var notes = new List<string>();
        if (length > maxLength)
        {
            notes.Add(F($"{length:0.#} s is longer than this preset makes ({maxLength:0.#} s at most): {maxLength:0.#} s"));
            length = maxLength;
        }

        int Snap(double frames) => Math.Max(step + 1, (int)Math.Ceiling((Math.Round(frames) - 1) / step) * step + 1);
        // Snapped down, for the most frames that fit under max.
        int Floor(int frames) => Math.Max(step + 1, (frames - 1) / step * step + 1);

        var want = Snap(length * fps);
        if (max is not { } limit || want <= limit)
            return new VideoPlan(fps, want, 1, want, notes.Count > 0 ? string.Join("; ", notes) : null);

        // One clip at a lower frame rate, when the model allows it.
        for (var f = fps - 1; f >= minFps; f--)
        {
            var frames = Snap(length * f);
            if (frames > limit) continue;
            notes.Add(F($"at {f} frames a second (the model makes {Secs(limit, fps)} at {fps} in one clip)"));
            return new VideoPlan(f, frames, 1, frames, string.Join("; ", notes));
        }

        var top = Floor(limit);
        if (!extend)
        {
            notes.Add(F($"{Secs(top, fps)}: the longest one clip of this model is, and this preset makes one clip only"));
            return new VideoPlan(fps, top, 1, top, string.Join("; ", notes));
        }

        // Clips that carry on from the last frame of the one before: each adds top - 1 new frames.
        var clips = (int)Math.Ceiling((want - 1) / (double)(top - 1));
        var rest = want - 1 - (clips - 1) * (top - 1);
        var last = Snap(rest + 1);
        notes.Add($"{clips} clips of up to {Secs(top, fps)}, each from the last frame of the one before");
        return new VideoPlan(fps, top, clips, last, string.Join("; ", notes));
    }

    private static string Secs(int frames, int fps) => F($"{(double)frames / fps:0.#} s");
    private static string F(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    private static string? S(IReadOnlyDictionary<string, string> s, string key) => s.TryGetValue(key, out var v) && v.Trim().Length > 0 ? v.Trim() : null;
    private static int? I(IReadOnlyDictionary<string, string> s, string key) => S(s, key) is { } v && int.TryParse(v, out var i) ? i : null;
    private static double? D(IReadOnlyDictionary<string, string> s, string key) =>
        S(s, key) is { } v && double.TryParse(v.TrimEnd('s', ' '), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
}
