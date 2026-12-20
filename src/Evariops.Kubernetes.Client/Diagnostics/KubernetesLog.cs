using System.Runtime.CompilerServices;

namespace Evariops.Kubernetes.Diagnostics;

/// <summary>A category of the log, and the methods that write to it without formatting a disabled message.</summary>
/// <param name="log">The log.</param>
/// <param name="category">The category.</param>
public readonly struct KubernetesLog(IKubernetesLog log, string category)
{
    /// <summary>The log.</summary>
    public IKubernetesLog Log { get; } = log ?? NullKubernetesLog.Instance;

    /// <summary>The category.</summary>
    public string Category { get; } = category;

    /// <summary>Whether a level is written.</summary>
    /// <param name="level">The level.</param>
    /// <returns>Whether messages of this level reach the log.</returns>
    public bool IsEnabled(KubernetesLogLevel level) => Log.IsEnabled(level);

    /// <summary>Opens the scope of work on one object (<see cref="IKubernetesLog.BeginObjectScope"/>).</summary>
    /// <param name="kind">The object's kind.</param>
    /// <param name="namespace">Its namespace; <see langword="null"/> when cluster-scoped.</param>
    /// <param name="name">Its name.</param>
    /// <returns>The scope, or <see langword="null"/>.</returns>
    public IDisposable? BeginObjectScope(string kind, string? @namespace, string name) => Log.BeginObjectScope(kind, @namespace, name);

    /// <summary>Writes a message, formatted only if its level is enabled.</summary>
    /// <param name="level">The level.</param>
    /// <param name="message">The message.</param>
    /// <param name="exception">The exception, if any.</param>
    public void Write(KubernetesLogLevel level, [InterpolatedStringHandlerArgument("", "level")] ref KubernetesLogMessage message, Exception? exception = null)
    {
        if (message.IsEnabled)
        {
            Log.Write(level, Category, message.ToStringAndClear(), exception);
        }
    }

    /// <summary>Writes a debug message, formatted only if debug is enabled.</summary>
    /// <param name="message">The message.</param>
    public void Debug([InterpolatedStringHandlerArgument("")] ref KubernetesLogMessage.Debug message)
    {
        if (message.Message.IsEnabled)
        {
            Log.Write(KubernetesLogLevel.Debug, Category, message.Message.ToStringAndClear(), null);
        }
    }

    /// <summary>Writes an information message, formatted only if information is enabled.</summary>
    /// <param name="message">The message.</param>
    public void Information([InterpolatedStringHandlerArgument("")] ref KubernetesLogMessage.Information message)
    {
        if (message.Message.IsEnabled)
        {
            Log.Write(KubernetesLogLevel.Information, Category, message.Message.ToStringAndClear(), null);
        }
    }

    /// <summary>Writes a warning, formatted only if warnings are enabled.</summary>
    /// <param name="message">The message.</param>
    /// <param name="exception">The exception, if any.</param>
    public void Warning([InterpolatedStringHandlerArgument("")] ref KubernetesLogMessage.Warning message, Exception? exception = null)
    {
        if (message.Message.IsEnabled)
        {
            Log.Write(KubernetesLogLevel.Warning, Category, message.Message.ToStringAndClear(), exception);
        }
    }

    /// <summary>Writes an error, formatted only if errors are enabled.</summary>
    /// <param name="message">The message.</param>
    /// <param name="exception">The exception, if any.</param>
    public void Error([InterpolatedStringHandlerArgument("")] ref KubernetesLogMessage.Error message, Exception? exception = null)
    {
        if (message.Message.IsEnabled)
        {
            Log.Write(KubernetesLogLevel.Error, Category, message.Message.ToStringAndClear(), exception);
        }
    }
}

/// <summary>
/// An interpolated message that formats nothing when its level is disabled: the arguments are not even converted
/// (PLAN ALLOC-9). Values are written with line breaks replaced, so that a logged value cannot forge a log line.
/// </summary>
[InterpolatedStringHandler]
public ref struct KubernetesLogMessage
{
    private DefaultInterpolatedStringHandler _builder;

    /// <summary>Starts a message.</summary>
    /// <param name="literalLength">The length of the literal parts.</param>
    /// <param name="formattedCount">The number of holes.</param>
    /// <param name="log">The log.</param>
    /// <param name="level">The level.</param>
    /// <param name="isEnabled">Whether the message is formatted at all.</param>
    public KubernetesLogMessage(int literalLength, int formattedCount, KubernetesLog log, KubernetesLogLevel level, out bool isEnabled)
    {
        IsEnabled = isEnabled = log.IsEnabled(level);
        _builder = isEnabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    internal KubernetesLogMessage(int literalLength, int formattedCount, bool isEnabled)
    {
        IsEnabled = isEnabled;
        _builder = isEnabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    /// <summary>Whether the level is enabled.</summary>
    public bool IsEnabled { get; }

    /// <summary>Appends a literal part.</summary>
    /// <param name="value">The text.</param>
    public void AppendLiteral(string value) => _builder.AppendLiteral(value);

    /// <summary>Appends a value.</summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The value.</param>
    public void AppendFormatted<T>(T value)
    {
        if (value is string text)
        {
            AppendFormatted(text.AsSpan());
            return;
        }
        _builder.AppendFormatted(value);
    }

    /// <summary>Appends a value with a format.</summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The value.</param>
    /// <param name="format">The format.</param>
    public void AppendFormatted<T>(T value, string? format) => _builder.AppendFormatted(value, format);

    /// <summary>Appends text, with its line breaks replaced by spaces.</summary>
    /// <param name="value">The text.</param>
    public void AppendFormatted(scoped ReadOnlySpan<char> value)
    {
        if (value.IndexOfAny('\r', '\n') < 0)
        {
            _builder.AppendFormatted(value);
            return;
        }
        foreach (char c in value)
        {
            _builder.AppendFormatted(c is '\r' or '\n' ? ' ' : c);
        }
    }

    /// <summary>The message.</summary>
    /// <returns>The text.</returns>
    public string ToStringAndClear() => _builder.ToStringAndClear();

    /// <summary>A debug message.</summary>
    [InterpolatedStringHandler]
    public ref struct Debug
    {
        /// <summary>Starts a debug message.</summary>
        /// <param name="literalLength">The length of the literal parts.</param>
        /// <param name="formattedCount">The number of holes.</param>
        /// <param name="log">The log.</param>
        /// <param name="isEnabled">Whether debug is enabled.</param>
        public Debug(int literalLength, int formattedCount, KubernetesLog log, out bool isEnabled)
            => Message = new KubernetesLogMessage(literalLength, formattedCount, isEnabled = log.IsEnabled(KubernetesLogLevel.Debug));

        /// <summary>The message.</summary>
        public KubernetesLogMessage Message;

        /// <summary>Appends a literal part.</summary>
        /// <param name="value">The text.</param>
        public void AppendLiteral(string value) => Message.AppendLiteral(value);

        /// <summary>Appends a value.</summary>
        /// <typeparam name="T">The value's type.</typeparam>
        /// <param name="value">The value.</param>
        public void AppendFormatted<T>(T value) => Message.AppendFormatted(value);

        /// <summary>Appends a value with a format.</summary>
        /// <typeparam name="T">The value's type.</typeparam>
        /// <param name="value">The value.</param>
        /// <param name="format">The format.</param>
        public void AppendFormatted<T>(T value, string? format) => Message.AppendFormatted(value, format);
    }

    /// <summary>An information message.</summary>
    [InterpolatedStringHandler]
    public ref struct Information
    {
        /// <summary>Starts an information message.</summary>
        /// <param name="literalLength">The length of the literal parts.</param>
        /// <param name="formattedCount">The number of holes.</param>
        /// <param name="log">The log.</param>
        /// <param name="isEnabled">Whether information is enabled.</param>
        public Information(int literalLength, int formattedCount, KubernetesLog log, out bool isEnabled)
            => Message = new KubernetesLogMessage(literalLength, formattedCount, isEnabled = log.IsEnabled(KubernetesLogLevel.Information));

        /// <summary>The message.</summary>
        public KubernetesLogMessage Message;

        /// <summary>Appends a literal part.</summary>
        /// <param name="value">The text.</param>
        public void AppendLiteral(string value) => Message.AppendLiteral(value);

        /// <summary>Appends a value.</summary>
        /// <typeparam name="T">The value's type.</typeparam>
        /// <param name="value">The value.</param>
        public void AppendFormatted<T>(T value) => Message.AppendFormatted(value);

        /// <summary>Appends a value with a format.</summary>
        /// <typeparam name="T">The value's type.</typeparam>
        /// <param name="value">The value.</param>
        /// <param name="format">The format.</param>
        public void AppendFormatted<T>(T value, string? format) => Message.AppendFormatted(value, format);
    }

    /// <summary>A warning.</summary>
    [InterpolatedStringHandler]
    public ref struct Warning
    {
        /// <summary>Starts a warning.</summary>
        /// <param name="literalLength">The length of the literal parts.</param>
        /// <param name="formattedCount">The number of holes.</param>
        /// <param name="log">The log.</param>
        /// <param name="isEnabled">Whether warnings are enabled.</param>
        public Warning(int literalLength, int formattedCount, KubernetesLog log, out bool isEnabled)
            => Message = new KubernetesLogMessage(literalLength, formattedCount, isEnabled = log.IsEnabled(KubernetesLogLevel.Warning));

        /// <summary>The message.</summary>
        public KubernetesLogMessage Message;

        /// <summary>Appends a literal part.</summary>
        /// <param name="value">The text.</param>
        public void AppendLiteral(string value) => Message.AppendLiteral(value);

        /// <summary>Appends a value.</summary>
        /// <typeparam name="T">The value's type.</typeparam>
        /// <param name="value">The value.</param>
        public void AppendFormatted<T>(T value) => Message.AppendFormatted(value);

        /// <summary>Appends a value with a format.</summary>
        /// <typeparam name="T">The value's type.</typeparam>
        /// <param name="value">The value.</param>
        /// <param name="format">The format.</param>
        public void AppendFormatted<T>(T value, string? format) => Message.AppendFormatted(value, format);
    }

    /// <summary>An error.</summary>
    [InterpolatedStringHandler]
    public ref struct Error
    {
        /// <summary>Starts an error.</summary>
        /// <param name="literalLength">The length of the literal parts.</param>
        /// <param name="formattedCount">The number of holes.</param>
        /// <param name="log">The log.</param>
        /// <param name="isEnabled">Whether errors are enabled.</param>
        public Error(int literalLength, int formattedCount, KubernetesLog log, out bool isEnabled)
            => Message = new KubernetesLogMessage(literalLength, formattedCount, isEnabled = log.IsEnabled(KubernetesLogLevel.Error));

        /// <summary>The message.</summary>
        public KubernetesLogMessage Message;

        /// <summary>Appends a literal part.</summary>
        /// <param name="value">The text.</param>
        public void AppendLiteral(string value) => Message.AppendLiteral(value);

        /// <summary>Appends a value.</summary>
        /// <typeparam name="T">The value's type.</typeparam>
        /// <param name="value">The value.</param>
        public void AppendFormatted<T>(T value) => Message.AppendFormatted(value);

        /// <summary>Appends a value with a format.</summary>
        /// <typeparam name="T">The value's type.</typeparam>
        /// <param name="value">The value.</param>
        /// <param name="format">The format.</param>
        public void AppendFormatted<T>(T value, string? format) => Message.AppendFormatted(value, format);
    }
}
