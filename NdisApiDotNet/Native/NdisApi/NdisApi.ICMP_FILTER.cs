// ----------------------------------------------
// <copyright file="NdisApi.ICMP_FILTER.cs" company="NT Kernel">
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
    /// The ICMP filter.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct ICMP_FILTER
    {
        /// <summary>
        /// Which of the fields below contain valid values and should be matched against the packet.
        /// </summary>
        public ICMP_FILTER_FIELDS m_ValidFields;

        /// <summary>
        /// The ICMP type range.
        /// </summary>
        public BYTE_RANGE m_TypeRange;

        /// <summary>
        /// The ICMP code range.
        /// </summary>
        public BYTE_RANGE m_CodeRange;
    }
}