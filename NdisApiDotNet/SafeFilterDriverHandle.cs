// ----------------------------------------------
// <copyright file="SafeFilterDriverHandle.cs" company="NT Kernel">
//    Copyright (c) NT Kernel Resources / Contributors
//                      All Rights Reserved.
//                    http://www.ntkernel.com
//                      ndisrd@ntkernel.com
// </copyright>
// ----------------------------------------------

using System;
using System.Collections.Generic;
using System.Security;
using Microsoft.Win32.SafeHandles;

namespace NdisApiDotNet;

[SecurityCritical]
public class SafeFilterDriverHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private readonly List<Action> _releaseActions = new();
    private volatile bool _isClosing;
    private bool _isReleased;

    /// <summary>
    /// Initializes a new instance of the <see cref="SafeFilterDriverHandle" /> class.
    /// </summary>
    [SecurityCritical]
    public SafeFilterDriverHandle() : base(true)
    { }

    /// <summary>
    /// Initializes a new instance of the <see cref="SafeFilterDriverHandle" /> class.
    /// </summary>
    /// <param name="ownsHandle">true to reliably release the handle during the finalization phase; false to prevent reliable release (not recommended).</param>
    [SecurityCritical]
    public SafeFilterDriverHandle(bool ownsHandle) : base(ownsHandle)
    { }

    /// <summary>
    /// Gets a value indicating whether closing this handle has been requested.
    /// </summary>
    /// <remarks>Unlike <see cref="System.Runtime.InteropServices.SafeHandle.IsClosed" />, this is also set while another thread still uses the handle.</remarks>
    internal bool IsClosing => _isClosing || IsClosed;

    /// <summary>
    /// Gets this handle for a native call, or throws if closing it has been requested.
    /// </summary>
    /// <returns>This handle.</returns>
    /// <remarks>The native handle stays open and usable as long as calls of several threads overlap, so without this these could go on after closing.</remarks>
    /// <exception cref="ObjectDisposedException">Closing this handle has been requested.</exception>
    internal SafeFilterDriverHandle ThrowIfClosing()
    {
        if (IsClosing)
            throw new ObjectDisposedException(nameof(SafeFilterDriverHandle), "The filter driver is closed, reopen it first.");

        return this;
    }

    /// <summary>
    /// Runs the action once the native handle has been closed, or immediately if that already happened.
    /// </summary>
    /// <param name="action">The action.</param>
    /// <remarks>Disposing this handle doesn't close the native handle while another thread still uses it.</remarks>
    internal void RunAfterRelease(Action action)
    {
        lock (_releaseActions)
        {
            if (!_isReleased)
            {
                _releaseActions.Add(action);
                return;
            }
        }

        action();
    }

    /// <inheritdoc />
    [SecurityCritical]
    protected override void Dispose(bool disposing)
    {
        _isClosing = true;
        base.Dispose(disposing);
    }

    /// <inheritdoc />
    [SecurityCritical]
    protected override bool ReleaseHandle()
    {
        Native.NdisApi.CloseFilterDriver(handle);

        lock (_releaseActions)
            _isReleased = true;

        foreach (Action action in _releaseActions)
            action();

        return true;
    }
}