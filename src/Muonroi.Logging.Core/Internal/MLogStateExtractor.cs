// Public only as a cross-package internal contract ([EditorBrowsable(Never)]); not consumer API.
#pragma warning disable CS1591
namespace Muonroi.Logging.Internal;

/// <summary>
/// Recovers the message template and arguments from the state that the <c>ILogger</c> extension methods
/// (<c>LogInformation</c>, …) pass to <see cref="ILogger.Log{TState}"/>, so records written through
/// <see cref="IMLog"/> keep their structure instead of becoming pre-rendered text.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class MLogStateExtractor
{
    private const string OriginalFormatKey = "{OriginalFormat}";

    public static (string Template, object?[] Args) Extract<TState>(TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (state is IReadOnlyList<KeyValuePair<string, object?>> pairs)
        {
            string? template = null;
            var args = new List<object?>(pairs.Count);
            foreach (KeyValuePair<string, object?> pair in pairs)
            {
                if (pair.Key == OriginalFormatKey)
                {
                    template = pair.Value as string;
                }
                else
                {
                    args.Add(pair.Value);
                }
            }

            if (template is not null)
            {
                return (template, args.ToArray());
            }
        }

        // No template available: pass the rendered text with no arguments, which MEL emits literally.
        return (formatter(state, exception), []);
    }
}
