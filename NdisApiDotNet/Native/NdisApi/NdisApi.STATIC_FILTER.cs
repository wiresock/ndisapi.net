// ----------------------------------------------
// <copyright file="NdisApi.STATIC_FILTER.cs" company="NT Kernel">
//    Copyright (c) NT Kernel Resources / Contributors
//                      All Rights Reserved.
//                    http://www.ntkernel.com
//                      ndisrd@ntkernel.com
// </copyright>
// ----------------------------------------------

using System;
using System.Runtime.InteropServices;

// ReSharper disable InconsistentNaming
// ReSharper disable CheckNamespace

namespace NdisApiDotNet.Native;

public static partial class NdisApi
{
    /// <summary>
    /// Defines a static filter entry.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct STATIC_FILTER
    {
        /// <summary>
        /// The adapter handle, or zero for all adapters.
        /// </summary>
        /// <remarks>Tables read by a 32-bit process on 64-bit Windows can contain <see cref="STATIC_FILTER_ADAPTER_UNMAPPED" />.</remarks>
        public ulong m_Adapter;

        /// <summary>
        /// The direction of the packets.
        /// </summary>
        public PACKET_FLAG m_dwDirectionFlags;

        /// <summary>
        /// The action to perform on the packets.
        /// </summary>
        public FILTER_PACKET_ACTION m_FilterAction;

        /// <summary>
        /// Which of the fields below contain valid values and should be matched against the packet.
        /// </summary>
        public STATIC_FILTER_FIELDS m_ValidFields;

        /// <summary>
        /// The time of the last counters reset (in seconds passed since 1 Jan 1980).
        /// </summary>
        public uint m_LastReset;

        /// <summary>
        /// The incoming packets passed through this filter.
        /// </summary>
        public ulong m_PacketsIn;

        /// <summary>
        /// The incoming bytes passed through this filter.
        /// </summary>
        public ulong m_BytesIn;

        /// <summary>
        /// The outgoing packets passed through this filter.
        /// </summary>
        public ulong m_PacketsOut;

        /// <summary>
        /// The outgoing bytes passed through this filter.
        /// </summary>
        public ulong m_BytesOut;

        /// <summary>
        /// The data link filter.
        /// </summary>
        public DATA_LINK_LAYER_FILTER m_DataLinkFilter;

        /// <summary>
        /// The network filter.
        /// </summary>
        public NETWORK_LAYER_FILTER m_NetworkFilter;

        /// <summary>
        /// The transport filter.
        /// </summary>
        public TRANSPORT_LAYER_FILTER m_TransportFilter;

        /// <summary>
        /// The process the filter belongs to, the driver removes the filter when this process exits.
        /// </summary>
        /// <remarks>Requires <see cref="STATIC_FILTER_FIELDS.PROCESS_ID_VALID" />.</remarks>
        public ulong m_ulProcessId;

        /// <summary>
        /// The unique identifier of the filter.
        /// </summary>
        /// <remarks>Requires <see cref="STATIC_FILTER_FIELDS.FILTER_ID_VALID" />.</remarks>
        public ulong m_ulUniqueFilterId;

        private readonly ulong m_ulReserved1;
        private readonly ulong m_ulReserved2;
        private readonly ulong m_ulReserved3;
        private readonly ulong m_ulReserved4;

        /// <summary>
        /// Gets or sets the adapter handle.
        /// </summary>
        public unsafe IntPtr AdapterHandle
        {
            // Converting through a pointer doesn't throw for STATIC_FILTER_ADAPTER_UNMAPPED in 32-bit processes.
            get => (IntPtr)(void*) m_Adapter;
            set => m_Adapter = (ulong)(void*) value;
        }

        /// <summary>
        /// The size of <see cref="STATIC_FILTER" />.
        /// </summary>
        public static int Size = Marshal.SizeOf<STATIC_FILTER>();
    }
}