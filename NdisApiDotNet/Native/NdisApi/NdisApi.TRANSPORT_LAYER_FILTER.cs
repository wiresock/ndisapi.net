// ----------------------------------------------
// <copyright file="NdisApi.TRANSPORT_LAYER_FILTER.cs" company="NT Kernel">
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
    /// Represents transport layer (OSI-7) filter level.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Pack = 1)]
    public struct TRANSPORT_LAYER_FILTER
    {
        /// <summary>
        /// The union selector, which must always be set to <see cref="FILTER_SELECT_FLAGS.TCPUDP" /> or <see cref="FILTER_SELECT_FLAGS.ICMP" />.
        /// </summary>
        [FieldOffset(0)]
        public FILTER_SELECT_FLAGS m_dwUnionSelector;

        /// <summary>
        /// The TCP/UDP filter.
        /// </summary>
        [FieldOffset(4)]
        public TCPUDP_FILTER m_TcpUdp;

        /// <summary>
        /// The ICMP filter.
        /// </summary>
        [FieldOffset(4)]
        public ICMP_FILTER m_Icmp;
    }
}