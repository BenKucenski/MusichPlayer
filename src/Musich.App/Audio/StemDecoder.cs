using System.IO;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NLayer.NAudioSupport;

namespace Musich.App.Audio;

/// <summary>Decodes a separated stem (WAV or MP3) into 16-bit samples in the playing song's rate and channel count.</summary>
public static class StemDecoder
{
    public static short[] Decode(byte[] audio, string extension, int sampleRate, int channels, CancellationToken ct = default)
    {
        using var stream = new MemoryStream(audio, writable: false);
        using WaveStream reader = extension == "mp3"
            ? new Mp3FileReaderBase(stream, wf => new Mp3FrameDecompressor(wf))
            : new WaveFileReader(stream);

        var source = reader.ToSampleProvider();
        source = (source.WaveFormat.Channels, channels) switch
        {
            (var a, var b) when a == b => source,
            (1, 2) => new MonoToStereoSampleProvider(source),
            (2, 1) => new StereoToMonoSampleProvider(source) { LeftVolume = .5f, RightVolume = .5f },
            _ => throw new InvalidDataException($"A stem with {source.WaveFormat.Channels} channels cannot be played as {channels}."),
        };
        if (source.WaveFormat.SampleRate != sampleRate) source = new WdlResamplingSampleProvider(source, sampleRate);

        var result = new List<short[]>();
        var total = 0;
        var buffer = new float[sampleRate * channels];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            var chunk = new short[read];
            for (var i = 0; i < read; i++) chunk[i] = (short)Math.Clamp(Math.Round(buffer[i] * 32767f), short.MinValue, short.MaxValue);
            result.Add(chunk);
            total += read;
        }

        var all = new short[total];
        var at = 0;
        foreach (var chunk in result)
        {
            chunk.CopyTo(all, at);
            at += chunk.Length;
        }
        return all;
    }
}
