using LibVLCSharp.Shared;
using Rokat.Media.Audio;

namespace Rokat.Media.LibVLC;

/// <summary>Uses the shipped VLC Opus encoder to create 48 kHz mono Ogg drafts without an external process.</summary>
public sealed class LibVlcVoiceMessageEncoder : IVoiceMessageEncoder
{
    public async Task EncodeAsync(string wavePath, string destinationPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wavePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        await Task.Run(async () =>
        {
            LibVlcRuntime.Initialize();
            using var engine = new LibVLCSharp.Shared.LibVLC("--no-video", "--no-osd", "--quiet");
            using var media = new LibVLCSharp.Shared.Media(engine, new Uri(Path.GetFullPath(wavePath)));
            // Use generated paths only, and escape VLC's option-string delimiters separately from URI syntax.
            var output = Path.GetFullPath(destinationPath).Replace("\\", "/", StringComparison.Ordinal)
                .Replace("'", "\\'", StringComparison.Ordinal);
            // VLC's native Ogg muxer emits an empty Opus EOS packet rejected by strict FFmpeg decoding.
            // Use its bundled libavformat muxer to finalize the last audio page correctly.
            media.AddOption(
                $":sout=#transcode{{vcodec=none,acodec=opus,ab=32,channels=1,samplerate=48000}}:std{{access=file,mux=avformat{{mux=ogg}},dst='{output}'}}");
            media.AddOption(":sout-all");
            media.AddOption(":no-sout-keep");
            media.AddOption(":sout-transcode-audio-sync");
            using var player = new MediaPlayer(engine);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.EndReached += OnEnded;
            player.EncounteredError += OnError;
            try
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (!player.Play(media)) throw new InvalidDataException("The Opus encoder could not be started.");
                await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                // Never stop/dispose on a LibVLC event callback; native Stop joins those threads.
                player.Stop();
                player.EndReached -= OnEnded;
                player.EncounteredError -= OnError;
            }
            return;

            void OnEnded(object? sender, EventArgs args)
            {
                completion.TrySetResult();
            }

            void OnError(object? sender, EventArgs args)
            {
                completion.TrySetException(new InvalidDataException("Opus encoding failed."));
            }
        }, timeout.Token).ConfigureAwait(false);
    }
}
