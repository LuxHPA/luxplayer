// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;

namespace LuxHPA.Player.Diagnostics;

/// <summary>
/// The parts of the player that log, each with its own <c>-d</c> level
/// </summary>
public enum LogComponent
{
    /// <summary>
    /// <c>output</c>
    /// </summary>
    Output,

    /// <summary>
    /// <c>middleware</c>
    /// </summary>
    Middleware,
}

/// <summary>
/// The <c>-d</c> levels, one per component; info by default
/// </summary>
public sealed class LogFilters
{
    #region Fields

    /// <summary>
    /// The level of each component, indexed by <see cref="LogComponent"/>
    /// </summary>
    private readonly LogLevel[] _levels = new LogLevel[Enum.GetValues<LogComponent>().Length];

    #endregion

    #region Constructor

    /// <summary>
    /// Every component at <see cref="LogLevel.Info"/>
    /// </summary>
    public LogFilters()
    {
        Array.Fill(this._levels, LogLevel.Info);
    }

    #endregion

    #region Internal methods

    /// <summary>
    /// Applies one <c>COMPONENT=LEVEL</c>; <c>all</c> sets every component
    /// </summary>
    /// <param name="value">The value of <c>-d</c></param>
    /// <exception cref="PlayerException">The value has no <c>=</c>, or names an unknown component or
    /// level</exception>
    internal void Set(string value)
    {
        int equals = value.IndexOf('=');
        if (equals < 0)
            throw new PlayerException("log requires COMPONENT=LEVEL");
        string component = value.Substring(0, equals);
        LogLevel level = value.Substring(equals + 1) switch
        {
            "error" => LogLevel.Error,
            "warn" => LogLevel.Warn,
            "info" => LogLevel.Info,
            "debug" => LogLevel.Debug,
            _ => throw new PlayerException("-d level must be error, warn, info or debug"),
        };
        if (component == "all")
        {
            Array.Fill(this._levels, level);
            return;
        }
        foreach (LogComponent known in Enum.GetValues<LogComponent>())
        {
            if (known.ToString().ToLowerInvariant() == component)
            {
                this._levels[(int)known] = level;
                return;
            }
        }
        throw new PlayerException("-d log must be all, output or middleware");
    }

    #endregion

    #region Properties

    /// <summary>
    /// The level of <paramref name="component"/>, set before the player starts
    /// </summary>
    /// <param name="component">The component</param>
    public LogLevel this[LogComponent component]
    {
        get => this._levels[(int)component];
        set => this._levels[(int)component] = value;
    }

    #endregion
}
