using System;
using System.IO;
using System.Media;
using System.Threading;
using System.Threading.Tasks;

namespace Brio.Services;

internal sealed class NailongLaugh : IDisposable
{
    private readonly Lock _gate = new();
    private SoundPlayer? _playing;
    private bool _disposed;

    public void Play(bool enabled)
    {
        if(!enabled) return;
        lock(_gate)
        {
            if(_disposed || _playing != null) return;
            // Reserve the player before queueing so a double click cannot start two tasks.
            var player = _playing = new SoundPlayer();
            _ = Task.Run(() => PlayOnce(player));
        }
    }

    private void PlayOnce(SoundPlayer player)
    {
        try
        {
            using var stream = typeof(NailongLaugh).Assembly.GetManifestResourceStream(
                "Brio.Resources.Embedded.Sounds.NailongLaugh.wav") ?? throw new FileNotFoundException("NailongLaugh.wav");
            player.Stream = stream;
            player.Load();
            lock(_gate)
            {
                if(_disposed || _playing != player) return;
            }
            // The worker owns the stream until playback completes. Never block the game thread.
            player.PlaySync();
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "无法播放奶龙笑声");
        }
        finally
        {
            lock(_gate)
            {
                if(_playing == player) _playing = null;
            }
            player.Dispose();
        }
    }

    public void Dispose()
    {
        lock(_gate)
        {
            if(_disposed) return;
            _disposed = true;
            if(_playing?.IsLoadCompleted == true) _playing.Stop();
        }
    }
}
