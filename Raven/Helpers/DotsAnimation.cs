using Microsoft.UI.Xaml.Controls;

namespace Raven.Helpers;

/// <summary>Animates dots after a text ("Installing.  " → "Installing.. " → "Installing...") until stopped.</summary>
public sealed class DotsAnimation
{
    // A fixed-width tail keeps the text from shifting the layout as the dots change.
    private static readonly string[] Tails = [".  ", ".. ", "..."];

    private CancellationTokenSource? _cts;

    public void Start(TextBlock target, string text = "") => Start(value => target.Text = value, text);

    public void Start(Action<string> updateText, string text = "")
    {
        Stop();
        _cts = new CancellationTokenSource();
        _ = RunAsync(updateText, text, _cts.Token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private static async Task RunAsync(Action<string> updateText, string text, CancellationToken ct)
    {
        try
        {
            for (var i = 0; ; i = (i + 1) % Tails.Length)
            {
                updateText(text + Tails[i]);
                await Task.Delay(500, ct);
            }
        }
        catch (OperationCanceledException) { }
    }
}
