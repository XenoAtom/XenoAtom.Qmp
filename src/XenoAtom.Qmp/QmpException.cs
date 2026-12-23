// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Qmp;

/// <summary>
/// Base exception type for QEMU Machine Protocol (QMP) client failures.
/// </summary>
public class QmpException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="QmpException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    public QmpException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="QmpException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying exception.</param>
    public QmpException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Exception thrown when the QMP server rejects a command with a structured QMP error response.
/// </summary>
public sealed class QmpCommandException : QmpException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="QmpCommandException"/> class.
    /// </summary>
    /// <param name="errorClass">The QMP error class (for example <c>GenericError</c> or <c>CommandNotFound</c>).</param>
    /// <param name="errorDescription">The human-readable error description returned by QEMU.</param>
    /// <param name="commandName">The QMP command name that failed, if known.</param>
    public QmpCommandException(string errorClass, string errorDescription, string? commandName = null)
        : base(BuildMessage(errorClass, errorDescription, commandName))
    {
        ArgumentNullException.ThrowIfNull(errorClass);
        ArgumentNullException.ThrowIfNull(errorDescription);
        ErrorClass = errorClass;
        ErrorDescription = errorDescription;
        CommandName = commandName;
    }

    /// <summary>
    /// Gets the QMP error class.
    /// </summary>
    public string ErrorClass { get; }

    /// <summary>
    /// Gets the QMP error description.
    /// </summary>
    public string ErrorDescription { get; }

    /// <summary>
    /// Gets the QMP command name that produced the error, if known.
    /// </summary>
    public string? CommandName { get; }

    private static string BuildMessage(string errorClass, string errorDescription, string? commandName)
    {
        return string.IsNullOrEmpty(commandName)
            ? $"QMP command failed ({errorClass}): {errorDescription}"
            : $"QMP command '{commandName}' failed ({errorClass}): {errorDescription}";
    }
}

/// <summary>
/// Exception thrown when the QMP stream violates framing, JSON structure, handshake rules, or disconnects unexpectedly.
/// </summary>
public sealed class QmpProtocolException : QmpException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="QmpProtocolException"/> class.
    /// </summary>
    /// <param name="message">The protocol error message.</param>
    public QmpProtocolException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="QmpProtocolException"/> class.
    /// </summary>
    /// <param name="message">The protocol error message.</param>
    /// <param name="innerException">The underlying exception.</param>
    public QmpProtocolException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
