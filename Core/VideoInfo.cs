using static Safelight.Core.Loc;

namespace Safelight.Core;

/// <summary>The formats and the bitrates of a video, as the player knows them.</summary>
public static class VideoInfo
{
    public static List<(string label, string text)> Of(MpvPlayer p, string path)
    {
        var info = new List<(string, string)>();
        if (p.Get("path") != path)
            return info;   // it is still at the file before, or at the next one already
        var audio = Written(p, "audio");
        if (audio == 0)
            audio = p.GetInt("audio-bitrate");   // measured while it plays, and for sound that is nearly the same all the time
        if ((p.Get("video-codec-name") ?? p.Get("video-format")) is { } video)
        {
            var bits = Written(p, "video");
            var rate = Rate(bits);
            // Matroska may say nothing about it: the video is what the sound leaves of the file
            if (bits == 0 && p.GetDouble("duration") is > 0 and var seconds)
                rate = Rate((long)(p.GetInt("file-size") * 8 / seconds) - audio, "≈ ");
            info.Add((Tr("Video"), Line(video.ToUpperInvariant(), $"{p.GetDouble("container-fps"):0.##} {Tr("fps")}", rate)));
        }
        if (p.Get("audio-codec-name") is { } sound)
        {
            var channels = $"{p.GetInt("audio-params/channel-count")} {Tr("ch")}";
            var samples = $"{p.GetInt("audio-params/samplerate") / 1000.0:0.#} {Tr("kHz")}";
            info.Add((Tr("Audio"), Line(sound.ToUpperInvariant(), channels, samples, Rate(audio))));
        }
        return info;
    }

    static string Line(params string?[] parts) => string.Join("  ·  ", parts.Where(x => x != null));

    /// <summary>The average bitrate as the file itself gives it, 0 when it does not.</summary>
    static long Written(MpvPlayer p, string type)
    {
        var track = $"current-tracks/{type}/";
        if (p.GetInt(track + "demux-bitrate") is > 0 and var rate)
            return rate;
        return long.TryParse(p.Get(track + "metadata/by-key/BPS") ?? p.Get(track + "metadata/by-key/BPS-eng"), out var tag) ? tag : 0;
    }

    static string? Rate(long bits, string about = "") => bits switch
    {
        <= 0 => null,
        >= 1_000_000 => $"{about}{bits / 1e6:0.#} {Tr("Mbps")}",
        _ => $"{about}{bits / 1000.0:0} {Tr("kbps")}"
    };
}
