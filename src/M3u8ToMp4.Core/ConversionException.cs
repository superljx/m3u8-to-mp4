namespace M3u8ToMp4.Core;

public sealed class ConversionException(string message, string? diagnostic = null) : Exception(message)
{
    public string? Diagnostic { get; } = diagnostic;
}
