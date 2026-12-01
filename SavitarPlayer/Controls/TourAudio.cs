using System.IO;
using System.Media;

namespace SavitarPlayer.Controls;

/// <summary>
/// Plays the tour's recorded narration: one bundled wav per stop, awaited for the
/// clip's own length so the ring and the arrow cannot run ahead of the line
/// (0.60.52).
///
/// <see cref="SoundPlayer"/> and a read of the wav header, not
/// <see cref="System.Windows.Media.MediaPlayer"/>: the media player goes through
/// the machine's codec stack, and on this desktop it never opened these files - it
/// raised no audible line and the tour fell back to the robotic system voice
/// (measured 2026-11-26). The clips are 24 kHz 16-bit PCM, which is exactly what
/// <see cref="SoundPlayer"/> plays, and the header's byte rate gives the duration
/// the wait needs.
///
/// The clips are the only voice: a language with no set of its own plays nothing
/// at all, and every stop then falls back to the caption's own reading time -
/// which is also what a viewer with no sound reads, since the caption carries the
/// line itself.
/// </summary>
public sealed class TourAudio : IDisposable
{
    private SoundPlayer? _player;
    private CancellationTokenSource? _playing;
    private bool _disposed;

    /// <summary>Plays one clip and completes when its own length has passed. False
    /// when the file is missing, not a wav, or the device refused it.</summary>
    public async Task<bool> PlayAsync(string path)
    {
        if (_disposed || string.IsNullOrEmpty(path) || !File.Exists(path))
            return false;

        var seconds = WavSeconds(path);
        if (seconds <= 0)
            return false;

        var playing = new CancellationTokenSource();
        var player = new SoundPlayer(path);
        try
        {
            player.Load();
            _playing = playing;
            _player = player;
            player.Play();
        }
        catch
        {
            player.Dispose();
            if (ReferenceEquals(_playing, playing))
                _playing = null;
            return false;
        }

        try
        {
            // The fade on each clip is 8 ms, so the wait is the clip's own length
            // rather than an estimate of it.
            await Task.Delay(TimeSpan.FromSeconds(seconds), playing.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (ReferenceEquals(_playing, playing))
            {
                _playing = null;
                _player = null;
            }

            playing.Dispose();
            try { player.Dispose(); } catch { /* already stopped */ }
        }

        return true;
    }

    /// <summary>Stops the clip at once, so a skip does not have to be listened to.</summary>
    public void Stop()
    {
        try
        {
            _player?.Stop();
        }
        catch
        {
            // Best effort: the window is going away.
        }

        try
        {
            _playing?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already finished.
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Stop();
    }

    /// <summary>
    /// The clip's length from its own header: RIFF chunks walked to the byte rate
    /// in <c>fmt </c> and the size of <c>data</c>. Zero for anything that is not a
    /// wav this player wrote, which sends the stop to its fallback.
    /// </summary>
    private static double WavSeconds(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            if (stream.Length < 44 || new string(reader.ReadChars(4)) != "RIFF")
                return 0;

            reader.ReadInt32();
            if (new string(reader.ReadChars(4)) != "WAVE")
                return 0;

            var byteRate = 0;
            while (stream.Position + 8 <= stream.Length)
            {
                var id = new string(reader.ReadChars(4));
                var size = reader.ReadInt32();
                if (id == "fmt ")
                {
                    reader.ReadInt16();
                    reader.ReadInt16();
                    reader.ReadInt32();
                    byteRate = reader.ReadInt32();
                    stream.Position += Math.Max(0, size - 12);
                }
                else if (id == "data")
                {
                    return byteRate > 0 ? (double)size / byteRate : 0;
                }
                else
                {
                    stream.Position += size + (size & 1);
                }
            }
        }
        catch (IOException)
        {
            // An unreadable or truncated clip is a stop without a voice, not a
            // crash; EndOfStreamException is one of these.
        }

        return 0;
    }
}
