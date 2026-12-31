// ----------------------------------------------
// <copyright file="PinnedManagedArrayAllocator.cs" company="NT Kernel">
//    Copyright (c) NT Kernel Resources / Contributors
//                      All Rights Reserved.
//                    http://www.ntkernel.com
//                      ndisrd@ntkernel.com
// </copyright>
// ----------------------------------------------

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NdisApiDotNet;

#if NETCOREAPP
[SkipLocalsInit]
#endif
internal sealed class PinnedManagedArrayAllocator<T> : IDisposable where T : struct
{
    private readonly object _lock = new();

    private bool _isDisposed;
    private readonly Dictionary<IntPtr, T[]> _ptrToArrays;
    private readonly Dictionary<IntPtr, GCHandle> _ptrToGcHandles;

    /// <summary>
    /// Initializes a new instance of the <see cref="PinnedManagedArrayAllocator{T}" /> class.
    /// </summary>
    public PinnedManagedArrayAllocator()
    {
        _ptrToArrays = new Dictionary<IntPtr, T[]>();
        _ptrToGcHandles = new Dictionary<IntPtr, GCHandle>();
    }

    /// <summary>
    /// Allocates the array.
    /// </summary>
    /// <param name="length">The length of the array.</param>
    /// <returns><see cref="IntPtr" />.</returns>
    public IntPtr AllocateArray(int length)
    {
        IntPtr ptr;

        // The arrays back native structures with flags, counts and pointers, so these must not contain stale data.
        var array = new T[length];

        lock (_lock)
        {
            if (_isDisposed)
                throw new ObjectDisposedException(nameof(PinnedManagedArrayAllocator<T>));

            var gcHandle = GCHandle.Alloc(array, GCHandleType.Pinned);
            ptr = gcHandle.AddrOfPinnedObject();

            _ptrToArrays.Add(ptr, array);
            _ptrToGcHandles.Add(ptr, gcHandle);
        }

        return ptr;
    }

    /// <summary>
    /// Frees the array.
    /// </summary>
    /// <param name="arrayPointer">The array pointer.</param>
    public void FreeArray(IntPtr arrayPointer)
    {
        lock (_lock)
        {
#if NETCOREAPP
			if (_ptrToGcHandles.Remove(arrayPointer, out GCHandle handle))
                handle.Free();
#else
			if (_ptrToGcHandles.TryGetValue(arrayPointer, out GCHandle handle))
			{
				_ptrToGcHandles.Remove(arrayPointer);
				handle.Free();
			}
#endif

			_ptrToArrays.Remove(arrayPointer);
        }
    }

    /// <summary>
    /// Gets the array of the array pointer.
    /// </summary>
    /// <param name="arrayPointer">The array pointer.</param>
    /// <returns><see cref="T" />s.</returns>
    public T[] GetArray(IntPtr arrayPointer)
    {
        lock (_lock)
            return _ptrToArrays[arrayPointer];
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            if (_isDisposed)
                return;

            _isDisposed = true;

            foreach (KeyValuePair<IntPtr, GCHandle> ptrToGcHandle in _ptrToGcHandles)
                ptrToGcHandle.Value.Free();

            _ptrToGcHandles.Clear();
            _ptrToArrays.Clear();
        }
    }
}