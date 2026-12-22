using System.Collections.Concurrent;
using System.Globalization;

namespace Evariops.Kubernetes.Operators;

/// <summary>
/// Places where a test makes the code fail on purpose (PLAN L4, mssql-operator's <c>Failpoint</c>): the moments a crash,
/// a pause or a refusal must leave the system safe. <see cref="Failpoints.None"/>, the default, does nothing and costs
/// nothing.
/// </summary>
public interface IFailpoints
{
    /// <summary>Does what <paramref name="name"/> is armed with, if it is: throw, wait, or end the process.</summary>
    /// <param name="name">The point's name, the application's: <c>after-intent</c>.</param>
    /// <param name="cancellationToken">Cancels a wait.</param>
    /// <returns>A task that completes once the point is passed.</returns>
    ValueTask HitAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>Thrown by a point armed with <c>throw</c>.</summary>
public sealed class FailpointException : Exception
{
    /// <summary>Creates the exception.</summary>
    public FailpointException()
    {
    }

    /// <summary>Creates the exception for a point.</summary>
    /// <param name="message">The point's name.</param>
    public FailpointException(string message)
        : base($"Failpoint {message} hit.")
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public FailpointException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Points armed by a test or by the chaos bench: <c>after-intent=throw;api-latency=delay:2000;after-promotion=exit</c>.
/// An action is <c>throw</c>, <c>delay:&lt;ms&gt;</c>, <c>exit</c> or <c>exit:&lt;code&gt;</c> (the process ends there, as
/// a crash would), optionally <c>count:&lt;n&gt;:&lt;action&gt;</c> to act on the n-th hit only. The variable that arms
/// them in a deployment is the application's (PLAN F2), never read by the library.
/// </summary>
public sealed class Failpoints : IFailpoints
{
    private readonly ConcurrentDictionary<string, Action> _armed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _hits = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    /// <summary>Points that do nothing: the default everywhere.</summary>
    public static IFailpoints None { get; } = new Inert();

    /// <summary>Points, none armed yet.</summary>
    /// <param name="time">The clock of the delays; the system's by default.</param>
    public Failpoints(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>Points armed from a specification: <c>name=action;name=action</c>.</summary>
    /// <param name="specification">The specification; empty or <see langword="null"/> for none.</param>
    /// <param name="time">The clock of the delays; the system's by default.</param>
    /// <returns>The points.</returns>
    /// <exception cref="FormatException">An entry or an action does not read.</exception>
    public static Failpoints Parse(string? specification, TimeProvider? time = null)
    {
        var points = new Failpoints(time);
        foreach (string entry in (specification ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = entry.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                throw new FormatException($"The failpoint '{entry}' is not name=action.");
            }
            points.Arm(entry[..eq].Trim(), entry[(eq + 1)..].Trim());
        }
        return points;
    }

    /// <summary>Arms a point.</summary>
    /// <param name="name">The point.</param>
    /// <param name="action"><c>throw</c>, <c>delay:&lt;ms&gt;</c>, <c>exit</c>, <c>exit:&lt;code&gt;</c>, each optionally after <c>count:&lt;n&gt;:</c>.</param>
    /// <exception cref="FormatException">The action does not read.</exception>
    public void Arm(string name, string action)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(action);
        _armed[name] = Action.Parse(action);
        _hits.TryRemove(name, out _);
    }

    /// <summary>Disarms a point.</summary>
    /// <param name="name">The point.</param>
    public void Disarm(string name) => _armed.TryRemove(name, out _);

    /// <summary>How many times an armed point was hit.</summary>
    /// <param name="name">The point.</param>
    /// <returns>The count.</returns>
    public int Hits(string name) => _hits.TryGetValue(name, out int hits) ? hits : 0;

    /// <inheritdoc/>
    public ValueTask HitAsync(string name, CancellationToken cancellationToken = default)
    {
        if (_armed.IsEmpty || !_armed.TryGetValue(name, out Action action))
        {
            return ValueTask.CompletedTask;
        }
        int hit = _hits.AddOrUpdate(name, 1, static (_, n) => n + 1);
        if (action.OnHit > 0 && hit != action.OnHit)
        {
            return ValueTask.CompletedTask;
        }
        switch (action.Kind)
        {
            case Kind.Throw:
                throw new FailpointException(name);
            case Kind.Exit:
                Environment.Exit(action.ExitCode);
                return ValueTask.CompletedTask;
            default:
                return new ValueTask(Task.Delay(action.Delay, _time, cancellationToken));
        }
    }

    private enum Kind
    {
        Throw,
        Delay,
        Exit,
    }

    private readonly record struct Action(Kind Kind, TimeSpan Delay, int ExitCode, int OnHit)
    {
        public static Action Parse(string text)
        {
            int onHit = 0;
            if (text.StartsWith("count:", StringComparison.Ordinal))
            {
                string[] parts = text.Split(':', 3);
                if (parts.Length != 3 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out onHit) || onHit < 1)
                {
                    throw new FormatException($"The failpoint action '{text}' is not count:<n>:<action>.");
                }
                text = parts[2];
            }
            if (text == "throw")
            {
                return new Action(Kind.Throw, default, 0, onHit);
            }
            if (text == "exit")
            {
                return new Action(Kind.Exit, default, 97, onHit);
            }
            if (text.StartsWith("exit:", StringComparison.Ordinal) && int.TryParse(text.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out int code))
            {
                return new Action(Kind.Exit, default, code, onHit);
            }
            if (text.StartsWith("delay:", StringComparison.Ordinal) && int.TryParse(text.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out int ms))
            {
                return new Action(Kind.Delay, TimeSpan.FromMilliseconds(ms), 0, onHit);
            }
            throw new FormatException($"The failpoint action '{text}' is not throw, delay:<ms>, exit or exit:<code>.");
        }
    }

    private sealed class Inert : IFailpoints
    {
        public ValueTask HitAsync(string name, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
