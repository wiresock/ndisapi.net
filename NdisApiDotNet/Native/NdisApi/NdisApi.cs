// ----------------------------------------------
// <copyright file="NdisApi.cs" company="NT Kernel">
//    Copyright (c) NT Kernel Resources / Contributors
//                      All Rights Reserved.
//                    http://www.ntkernel.com
//                      ndisrd@ntkernel.com
// </copyright>
// ----------------------------------------------

using System;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32.SafeHandles;

// ReSharper disable InconsistentNaming
// ReSharper disable CheckNamespace

namespace NdisApiDotNet.Native;

[SuppressUnmanagedCodeSecurity]
public static unsafe partial class NdisApi
{
    /// <summary>
    /// The file name of the NDIS API DLL.
    /// </summary>
    public const string DllName = "ndisapi.dll";

    /// <summary>
    /// The driver version these bindings match, in the format of <see cref="GetDriverVersion" />.
    /// </summary>
    public const uint NDISRD_VERSION = 0x08043000;

    /// <summary>
    /// The major version of <see cref="NDISRD_VERSION" />.
    /// </summary>
    public const uint NDISRD_MAJOR_VERSION = 0x0003;

    /// <summary>
    /// The minor version of <see cref="NDISRD_VERSION" />, with the build number in the low byte.
    /// </summary>
    public const uint NDISRD_MINOR_VERSION = 0x0804;

    /// <summary>
    /// The <see cref="STATIC_FILTER.m_Adapter" /> of a filter whose adapter is currently unknown to a 32-bit process on 64-bit Windows.
    /// </summary>
    /// <remarks>This is output-only: filters with this value are rejected. Do not replace it with zero, as that matches all adapters.</remarks>
    public const uint STATIC_FILTER_ADAPTER_UNMAPPED = 0xFFFFFFFF;

    /// <summary>
    /// The ether address length.
    /// </summary>
    public const int ETHER_ADDR_LENGTH = 6;

    /// <summary>
    /// The length of <see cref="INTERMEDIATE_BUFFER.m_Reserved" />.
    /// </summary>
    public const int INTERMEDIATE_BUFFER_RESERVED_LENGTH = 4;

    /// <summary>
    /// The maximum ether frame size.
    /// </summary>
    public const int MAX_ETHER_FRAME = 1514;

    /// <summary>
    /// The adapter list size.
    /// </summary>
    internal const int ADAPTER_LIST_SIZE = 32;

    /// <summary>
    /// The maximum adapter name length.
    /// </summary>
    internal const int ADAPTER_NAME_SIZE = 256;

    /// <summary>
    /// The WAN link buffer length.
    /// </summary>
    internal const int RAS_LINK_BUFFER_LENGTH = 2048;

    /// <summary>
    /// The WAN links maximum length.
    /// </summary>
    internal const int RAS_LINKS_MAX = 256;

    [DllImport(DllName, SetLastError = true)]
    public static extern SafeFilterDriverHandle OpenFilterDriver(byte[] pszDriverName);

    [DllImport(DllName)]
    public static extern void CloseFilterDriver(IntPtr hOpen);

    [DllImport(DllName)]
    public static extern uint GetDriverVersion(SafeFilterDriverHandle hOpen);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool GetTcpipBoundAdaptersInfo(SafeFilterDriverHandle hOpen, ref TCP_AdapterList adapters);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SendPacketToMstcp(SafeFilterDriverHandle hOpen, ref ETH_REQUEST packet);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SendPacketToAdapter(SafeFilterDriverHandle hOpen, ref ETH_REQUEST packet);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool ReadPacket(SafeFilterDriverHandle hOpen, ref ETH_REQUEST packet);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SendPacketsToMstcp(SafeFilterDriverHandle hOpen, ETH_M_REQUEST* packets);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SendPacketsToAdapter(SafeFilterDriverHandle hOpen, ETH_M_REQUEST* packets);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SendPacketsToAdaptersUnsorted(SafeFilterDriverHandle hOpen, IntPtr[] packets, uint dwPacketsNum, ref uint pdwPacketsSuccess);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SendPacketsToMstcpUnsorted(SafeFilterDriverHandle hOpen, IntPtr[] packets, uint dwPacketsNum, ref uint pdwPacketsSuccess);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool ReadPacketsUnsorted(SafeFilterDriverHandle hOpen, IntPtr[] packets, uint dwPacketsNum, ref uint pdwPacketsSuccess);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool ReadPackets(SafeFilterDriverHandle hOpen, ETH_M_REQUEST* packets);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SetAdapterMode(SafeFilterDriverHandle hOpen, ref ADAPTER_MODE mode);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool GetAdapterMode(SafeFilterDriverHandle hOpen, ref ADAPTER_MODE mode);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool FlushAdapterPacketQueue(SafeFilterDriverHandle hOpen, IntPtr hAdapter);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool GetAdapterPacketQueueSize(SafeFilterDriverHandle hOpen, IntPtr hAdapter, ref uint dwSize);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SetPacketEvent(SafeFilterDriverHandle hOpen, IntPtr hAdapter, SafeWaitHandle hEvent);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SetPacketEvent(SafeFilterDriverHandle hOpen, IntPtr hAdapter, IntPtr hEvent);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SetWANEvent(SafeFilterDriverHandle hOpen, SafeWaitHandle hWin32Event);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SetAdapterListChangeEvent(SafeFilterDriverHandle hOpen, SafeWaitHandle hWin32Event);

    /// <exception cref="ArgumentException">The length is larger than <see cref="PACKET_OID_DATA.DataCapacity" />, use the pointer overload instead.</exception>
    public static bool NdisrdRequest(SafeFilterDriverHandle hOpen, ref PACKET_OID_DATA oidData, bool set)
    {
        // The native side reads and writes this many bytes.
        if (oidData.Length > PACKET_OID_DATA.DataCapacity)
            throw new ArgumentException($"The length can't be larger than {PACKET_OID_DATA.DataCapacity} bytes, use {nameof(NdisApiDotNet.NdisApi.CreatePacketOidData)} and pass the pointer instead.", nameof(oidData));

        fixed (PACKET_OID_DATA* oidDataPointer = &oidData)
            return NdisrdRequest(hOpen, oidDataPointer, set);
    }

    [DllImport(DllName, SetLastError = true)]
    public static extern bool NdisrdRequest(SafeFilterDriverHandle hOpen, PACKET_OID_DATA* oidData, bool set);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool GetRasLinks(SafeFilterDriverHandle hOpen, IntPtr hAdapter, IntPtr pLinks);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SetHwPacketFilter(SafeFilterDriverHandle hOpen, IntPtr hAdapter, NDIS_PACKET_TYPE filter);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool GetHwPacketFilter(SafeFilterDriverHandle hOpen, IntPtr hAdapter, ref NDIS_PACKET_TYPE pFilter);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SetHwPacketFilterEvent(SafeFilterDriverHandle hOpen, IntPtr hAdapter, SafeWaitHandle hWin32Event);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SetHwPacketFilterEvent(SafeFilterDriverHandle hOpen, IntPtr hAdapter, IntPtr hWin32Event);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SetPacketFilterTable(SafeFilterDriverHandle hOpen, STATIC_FILTER_TABLE* pFilterList);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool AddStaticFilterFront(SafeFilterDriverHandle hOpen, ref STATIC_FILTER pFilter);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool AddStaticFilterBack(SafeFilterDriverHandle hOpen, ref STATIC_FILTER pFilter);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool InsertStaticFilter(SafeFilterDriverHandle hOpen, ref STATIC_FILTER pFilter, uint position);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool RemoveStaticFilter(SafeFilterDriverHandle hOpen, uint dwIndex);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool DeleteStaticFilterById(SafeFilterDriverHandle hOpen, ulong ulId);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool ResetPacketFilterTable(SafeFilterDriverHandle hOpen);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool GetPacketFilterTableSize(SafeFilterDriverHandle hOpen, ref uint pdwTableSize);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool GetPacketFilterTable(SafeFilterDriverHandle hOpen, STATIC_FILTER_TABLE* pFilterList);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool GetPacketFilterTableResetStats(SafeFilterDriverHandle hOpen, STATIC_FILTER_TABLE* pFilterList);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool EnablePacketFilterCache(SafeFilterDriverHandle hOpen);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool DisablePacketFilterCache(SafeFilterDriverHandle hOpen);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool EnablePacketFragmentCache(SafeFilterDriverHandle hOpen);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool DisablePacketFragmentCache(SafeFilterDriverHandle hOpen);

    [DllImport(DllName)]
    public static extern uint GetMTUDecrement();

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SetMTUDecrement(uint dwMtuDecrement);

    [DllImport(DllName)]
    public static extern MSTCP_FLAGS GetAdaptersStartupMode();

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SetAdaptersStartupMode(MSTCP_FLAGS dwStartupMode);

    [DllImport(DllName)]
    public static extern uint GetPoolSize();

    [DllImport(DllName, SetLastError = true)]
    public static extern bool SetPoolSize(uint dwPoolSize);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool IsDriverLoaded(SafeFilterDriverHandle hOpen);

    [DllImport(DllName)]
    public static extern uint GetBytesReturned(SafeFilterDriverHandle hOpen);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool GetIntermediateBufferPoolSize(SafeFilterDriverHandle hOpen, ref uint pdwSize);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool IsNdiswanIp([MarshalAs(UnmanagedType.LPStr)] string adapterName);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool IsNdiswanIpv6([MarshalAs(UnmanagedType.LPStr)] string adapterName);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool IsNdiswanBh([MarshalAs(UnmanagedType.LPStr)] string adapterName);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool ConvertWindows2000AdapterName(byte* szAdapterName, byte* szUserFriendlyName, uint dwUserFriendlyNameLength);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool ConvertWindows9xAdapterName(byte* szAdapterName, byte* szUserFriendlyName, uint dwUserFriendlyNameLength);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool ConvertWindowsNTAdapterName(byte* szAdapterName, byte* szUserFriendlyName, uint dwUserFriendlyNameLength);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool InitializeFastIo(SafeFilterDriverHandle hOpen, FAST_IO_SECTION* pFastIo, uint dwSize);

    [DllImport(DllName, SetLastError = true)]
    public static extern bool AddSecondaryFastIo(SafeFilterDriverHandle hOpen, FAST_IO_SECTION* pFastIo, uint dwSize);

    [DllImport(DllName)]
    public static extern void RecalculateIPChecksum(INTERMEDIATE_BUFFER* pPacket);

    [DllImport(DllName)]
    public static extern void RecalculateICMPChecksum(INTERMEDIATE_BUFFER* pPacket);

    [DllImport(DllName)]
    public static extern void RecalculateTCPChecksum(INTERMEDIATE_BUFFER* pPacket);

    [DllImport(DllName)]
    public static extern void RecalculateUDPChecksum(INTERMEDIATE_BUFFER* pPacket);
}