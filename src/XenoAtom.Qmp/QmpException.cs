// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Qmp;

/// <summary>
/// The base of the exceptions of this library. It is also the type to catch when the reason does not matter.
/// </summary>
public abstract class QmpException : Exception
{
    private protected QmpException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// QEMU has refused a command, or the command has failed. The connection still works.
/// </summary>
public sealed class QmpCommandException : QmpException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="QmpCommandException"/> class.
    /// </summary>
    /// <param name="errorClass">The class of the error, such as <c>GenericError</c>.</param>
    /// <param name="errorDescription">What QEMU says about it.</param>
    /// <param name="commandName">The name of the command.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public QmpCommandException(string errorClass, string errorDescription, string commandName)
        : base($"The command '{commandName}' of QEMU has failed: {errorDescription} ({errorClass})")
    {
        ArgumentNullException.ThrowIfNull(errorClass);
        ArgumentNullException.ThrowIfNull(errorDescription);
        ArgumentNullException.ThrowIfNull(commandName);
        ErrorClass = errorClass;
        ErrorDescription = errorDescription;
        CommandName = commandName;
    }

    /// <summary>
    /// Gets the class of the error: <c>CommandNotFound</c> when this QEMU does not have the command, <c>DeviceNotFound</c> for some devices that are not there, and <c>GenericError</c> for nearly everything else.
    /// </summary>
    public string ErrorClass { get; }

    /// <summary>
    /// Gets what QEMU says about the error. It is a text for people, and changes from version to version.
    /// </summary>
    public string ErrorDescription { get; }

    /// <summary>
    /// Gets the name of the command.
    /// </summary>
    public string CommandName { get; }
}

/// <summary>
/// There is no connection to QEMU, or it has ended: nobody listens, QEMU has ended, or the network is broken.
/// </summary>
public sealed class QmpConnectionException : QmpException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="QmpConnectionException"/> class.
    /// </summary>
    /// <param name="message">What has happened.</param>
    /// <param name="innerException">The error of the stream or of the socket, or <see langword="null"/>.</param>
    public QmpConnectionException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The other side has sent something that is not QMP, or a message that is too long. This ends the connection.
/// </summary>
public sealed class QmpProtocolException : QmpException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="QmpProtocolException"/> class.
    /// </summary>
    /// <param name="message">What is wrong.</param>
    /// <param name="innerException">The error of the JSON reader, or <see langword="null"/>.</param>
    public QmpProtocolException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
