// ----------------------------------------------
// <copyright file="NdisApi.BYTE_RANGE.cs" company="NT Kernel">
//    Copyright (c) NT Kernel Resources / Contributors
//                      All Rights Reserved.
//                    http://www.ntkernel.com
//                      ndisrd@ntkernel.com
// </copyright>
// ----------------------------------------------

using System.Runtime.InteropServices;

// ReSharper disable InconsistentNaming
// ReSharper disable CheckNamespace

namespace NdisApiDotNet.Native;

public static partial class NdisApi
{
    /// <summary>
    /// The byte range.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct BYTE_RANGE
    {
        /// <summary>
        /// The start of the range.
        /// </summary>
        public byte m_StartRange;

        /// <summary>
        /// The end of the range.
        /// </summary>
        public byte m_EndRange;

        /// <summary>
        /// Initializes a new instance of the <see cref="BYTE_RANGE" /> struct.
        /// </summary>
        /// <param name="start">The start value.</param>
        /// <param name="end">The end value.</param>
        public BYTE_RANGE(byte start, byte end)
        {
            m_StartRange = start;
            m_EndRange = end;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="BYTE_RANGE" /> struct.
        /// </summary>
        /// <param name="value">The value.</param>
        public BYTE_RANGE(byte value)
        {
            m_StartRange = value;
            m_EndRange = value;
        }
    }
}