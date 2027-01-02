# NDISAPI.NET

NDISAPI.NET is a .NET library that provides a C# interface for interacting with the [Windows Packet Filter](https://www.ntkernel.com/windows-packet-filter/) driver. This library is part of the Windows Packet Filter project, a high-performance, lightweight packet filtering framework for Windows that allows developers to efficiently manipulate network packets.

## Features

- **Enumerate Network Adapters**: Enumerate all network interfaces on your system.
- **Query and Set Network Adapter Properties**: Query and modify the properties of network adapters.
- **Capture and Analyze Packets**: Capture network packets and analyze their content.
- **Filter and Modify Packets**: Filter network packets based on various parameters and modify packets.
- **Send Raw Packets**: Send raw packets, a powerful tool for network testing and simulation.

## Requirements

This version matches ndisapi and the Windows Packet Filter driver **3.8.4**. Place the `ndisapi.dll` of the [same release](https://github.com/wiresock/ndisapi/releases) and your process architecture next to your application, and install the matching driver.

An `ndisapi.dll` older than 3.7.1 uses a smaller `STATIC_FILTER` and can't be combined with this version. To check the version of the loaded driver, call `NdisApi.IsDriverLoaded()` first and then compare `NdisApi.GetNativeVersion()` with `Native.NdisApi.NDISRD_VERSION`. Without a loaded driver the version is `0xFFFFFFFF`, which would pass a check for 3.8.4 or newer.

Fast I/O and the unsorted packet methods, such as `ReadPacketsUnsorted`, don't work in 32-bit processes on 64-bit Windows. They return `false` there.

### Upgrading to 3.8.4

- **IPv4 filter addresses are now converted to network byte order**, which the driver expects. This affects `IP_SUBNET_V4` and `IP_RANGE_V4` when created from or assigned an `IPAddress`. If your code reverses the address as a workaround, remove that, as the filter would otherwise silently match the wrong addresses. Values written directly to `m_Ip`, `m_IpMask`, `m_StartIp` and `m_EndIp` are not converted.
- `SetPacketFilterTable`, `GetPacketFilterTable` and `GetPacketFilterTableResetStats` throw if a table passed by value has more than one filter, see [Static Filters](#static-filters).
- `PACKET_OID_DATA` has room for 256 bytes of data, so it can be used as a local variable. `SetData` and `NdisrdRequest` with a `ref` structure throw for more; use `CreatePacketOidData` and pass the pointer instead.

## Static Filters

Pass filters as an array, or as a pointer to a table from `CreateStaticFilterTable`. A `STATIC_FILTER_TABLE` passed by value only holds a single filter, so larger tables are rejected.

```csharp
using static NdisApiDotNet.Native.NdisApi;

var redirectDns = new STATIC_FILTER
{
    m_dwDirectionFlags = PACKET_FLAG.PACKET_FLAG_ON_SEND,
    m_FilterAction = FILTER_PACKET_ACTION.FILTER_PACKET_REDIRECT,
    m_ValidFields = STATIC_FILTER_FIELDS.NETWORK_LAYER_VALID | STATIC_FILTER_FIELDS.TRANSPORT_LAYER_VALID
};

redirectDns.m_NetworkFilter.m_dwUnionSelector = FILTER_SELECT_FLAGS.IPV4;
redirectDns.m_NetworkFilter.m_IPv4.m_ValidFields = IP_V4_FILTER_FIELDS.IP_V4_FILTER_PROTOCOL;
redirectDns.m_NetworkFilter.m_IPv4.m_Protocol = 17; // UDP.
redirectDns.m_TransportFilter.m_dwUnionSelector = FILTER_SELECT_FLAGS.TCPUDP;
redirectDns.m_TransportFilter.m_TcpUdp.m_ValidFields = TCPUDP_FILTER_FIELDS.TCPUDP_DEST_PORT;
redirectDns.m_TransportFilter.m_TcpUdp.m_DestPort = new PORT_RANGE(53);

var passOthers = new STATIC_FILTER
{
    m_dwDirectionFlags = PACKET_FLAG.PACKET_FLAG_ON_SEND | PACKET_FLAG.PACKET_FLAG_ON_RECEIVE,
    m_FilterAction = FILTER_PACKET_ACTION.FILTER_PACKET_PASS
};

if (!filter.SetPacketFilterTable(new[] { redirectDns, passOthers }))
    throw new Win32Exception(Marshal.GetLastWin32Error());

filter.GetPacketFilters(out STATIC_FILTER[] filters);
```

Individual filters can be changed with `AddStaticFilterFront`, `AddStaticFilterBack`, `InsertStaticFilter`, `RemoveStaticFilter` and `DeleteStaticFilterById`.

## Demo Code

The following demo code demonstrates how to use NDISAPI.NET to interact with the Windows Packet Filter driver, enumerate network adapters, set an adapter to packet filtering mode, and read packets from the network adapter.

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NdisApiDotNet;
using NdisApiDotNetPacketDotNet.Extensions;
using PacketDotNet;

namespace NdisApiDemo;

public class Program
{
    private static void Main()
    {
        var filter = NdisApi.Open();

        Console.WriteLine($"Version: {filter.GetVersion()}.");
        Console.WriteLine($"Loaded driver: {filter.IsDriverLoaded()}.");
        Console.WriteLine($"Installed driver: {filter.IsDriverInstalled()}.");

        // Create and set event for the adapters.
        var waitHandlesCollection = new List<AutoResetEvent>();

        var networkAdapters = filter.GetNetworkAdapters().ToList();

        for (int i = 0; i < networkAdapters.Count; i++)
        {
            NetworkAdapter networkAdapter = networkAdapters[i];
            if (networkAdapter.IsValid)
            {
                bool success = filter.SetAdapterMode(networkAdapter,
                                                     NdisApiDotNet.Native.NdisApi.MSTCP_FLAGS.MSTCP_FLAG_TUNNEL |
                                                     NdisApiDotNet.Native.NdisApi.MSTCP_FLAGS.MSTCP_FLAG_LOOPBACK_FILTER |
                                                     NdisApiDotNet.Native.NdisApi.MSTCP_FLAGS.MSTCP_FLAG_LOOPBACK_BLOCK);

                var resetEvent = new AutoResetEvent(false);

                success &= filter.SetPacketEvent(networkAdapter, resetEvent.SafeWaitHandle);

                if (success)
                {
                    Console.WriteLine($"Added {networkAdapter.FriendlyName} - {networkAdapter.Handle}.");

                    waitHandlesCollection.Add(resetEvent);
                    continue;
                }

                // Nothing will read the packets of this adapter, so don't leave it in tunnel mode.
                filter.ResetAdapterMode(networkAdapter);
            }

            // Keep the adapters aligned with the wait handles.
            networkAdapters.RemoveAt(i--);
        }

        AutoResetEvent[] waitHandlesAutoResetEvents = waitHandlesCollection.Cast<AutoResetEvent>().ToArray();
        WaitHandle[] waitHandles = waitHandlesCollection.Cast<WaitHandle>().ToArray();

        Task t1 = Task.Factory.StartNew(() => PassThruThread(filter, waitHandles, networkAdapters, waitHandlesAutoResetEvents));
        t1.Wait();

        Console.Read();
    }

    // ... PassThruThread reads the packets and sends them on, see NdisApiDemo/Program.cs ...
}
```

The complete example is in [NdisApiDemo/Program.cs](NdisApiDemo/Program.cs). It also shows how to read from all adapters at once with the unsorted methods, which don't work in [32-bit processes on 64-bit Windows](#requirements).
