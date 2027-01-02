using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using NdisApiDotNet;
using static NdisApiDotNet.Native.NdisApi;
using NdisApi = NdisApiDotNet.NdisApi;

int failures = 0;
int tests = 0;

void Run(string name, Action<NdisApi> test)
{
    tests++;
    NativeStub.Reset();
    try
    {
        using NdisApi api = NdisApi.Open();
        test(api);
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.WriteLine($"FAIL {name}: {exception.Message}");
    }
}

Run("static filter layout", _ =>
{
    int[] managed =
    [
        STATIC_FILTER.Size, STATIC_FILTER_TABLE.SizeOfHeader,
        Offset<STATIC_FILTER>(nameof(STATIC_FILTER.m_DataLinkFilter)), Offset<STATIC_FILTER>(nameof(STATIC_FILTER.m_NetworkFilter)),
        Offset<STATIC_FILTER>(nameof(STATIC_FILTER.m_TransportFilter)), Offset<STATIC_FILTER>(nameof(STATIC_FILTER.m_ulProcessId)),
        Offset<STATIC_FILTER>(nameof(STATIC_FILTER.m_ulUniqueFilterId)), Marshal.SizeOf<ICMP_FILTER>()
    ];

    for (int i = 0; i < managed.Length; i++)
        AssertEqual(NativeStub.Layout(i), managed[i], $"Layout value {i}");
});

Run("filter array round trip", api =>
{
    Assert(api.SetPacketFilterTable([Filter(1), Filter(2), Filter(3)]), "Setting the table failed.");
    AssertIds(1, 2, 3);
    Assert(api.GetPacketFilters(out STATIC_FILTER[] filters), "Getting the filters failed.");
    Assert(filters.Select(x => x.m_ulUniqueFilterId).SequenceEqual([1ul, 2ul, 3ul]), "The filters changed.");
    Assert(filters[2].m_NetworkFilter.m_IPv4.m_DestAddress.m_IpSubnet.Address.Equals(IPAddress.Parse("10.0.0.3")), "The address changed.");
});

Run("filter table pointer", api =>
{
    unsafe
    {
        STATIC_FILTER_TABLE* table = api.CreateStaticFilterTable(2);
        table->StaticFilters[0] = Filter(1);
        table->StaticFilters[1] = Filter(2);
        Assert(api.SetPacketFilterTable(table), "Setting the table failed.");
        api.DisposeObject(table);
    }
    AssertIds(1, 2);
});

Run("filter table by value", api =>
{
    Assert(api.GetPacketFilterTable(out STATIC_FILTER_TABLE empty) && empty.m_TableSize == 0, "An empty table was not returned.");
    var table = new STATIC_FILTER_TABLE { m_TableSize = 1, m_StaticFilters = Filter(7) };
    Assert(api.SetPacketFilterTable(table), "Setting a single filter failed.");
    Assert(api.GetPacketFilterTable(out STATIC_FILTER_TABLE single) && single.m_StaticFilters.m_ulUniqueFilterId == 7, "The filter was not returned.");
    table.m_TableSize = 2;
    AssertThrows<ArgumentException>(() => api.SetPacketFilterTable(table));
    AssertIds(7);
    api.SetPacketFilterTable([Filter(1), Filter(2)]);
    AssertThrows<InvalidOperationException>(() => api.GetPacketFilterTable(out _));
});

Run("reset stats", api =>
{
    STATIC_FILTER filter = Filter(1);
    filter.m_PacketsIn = 5;
    api.SetPacketFilterTable([filter, filter]);
    Assert(api.GetPacketFiltersResetStats(out STATIC_FILTER[] before) && before.All(x => x.m_PacketsIn == 5), "The stats were not returned.");
    Assert(api.GetPacketFilters(out STATIC_FILTER[] after) && after.All(x => x.m_PacketsIn == 0), "The stats were not reset.");
});

Run("individual filters", api =>
{
    STATIC_FILTER first = Filter(1), second = Filter(2), third = Filter(ulong.MaxValue - 1);
    Assert(api.AddStaticFilterBack(ref third) && api.AddStaticFilterFront(ref first) && api.InsertStaticFilter(ref second, 1), "Adding the filters failed.");
    AssertIds(1, 2, ulong.MaxValue - 1);
    Assert(api.DeleteStaticFilterById(ulong.MaxValue - 1) && api.RemoveStaticFilter(0), "Removing the filters failed.");
    AssertIds(2);
    Assert(!api.DeleteStaticFilterById(42), "An unknown filter was removed.");
    AssertEqual(1168, Marshal.GetLastWin32Error(), "The last error");
});

Run("IPv4 network byte order", api =>
{
    api.SetPacketFilterTable([Filter(1)]);
    AssertEqual(0x0100000Au, NativeStub.FilterDestination(0), "The native address");
    AssertEqual(0x0100000Au, new IP_RANGE_V4(IPAddress.Parse("::ffff:10.0.0.1")).m_StartIp, "The mapped address");
});

Run("ICMP filter", api =>
{
    var filter = new STATIC_FILTER();
    filter.m_TransportFilter.m_dwUnionSelector = FILTER_SELECT_FLAGS.ICMP;
    filter.m_TransportFilter.m_Icmp.m_TypeRange = new BYTE_RANGE(1, 2);
    filter.m_TransportFilter.m_Icmp.m_CodeRange = new BYTE_RANGE(3);
    api.SetPacketFilterTable([filter]);
    AssertEqual(0x03030201u, NativeStub.FilterIcmp(0), "The native ranges");
});

Run("unmapped adapter", _ =>
{
    var filter = new STATIC_FILTER { m_Adapter = STATIC_FILTER_ADAPTER_UNMAPPED };
    filter.AdapterHandle = filter.AdapterHandle;
    AssertEqual((ulong)STATIC_FILTER_ADAPTER_UNMAPPED, filter.m_Adapter, "The adapter");
});

Run("send more packets than one batch", api =>
{
    unsafe
    {
        ETH_M_REQUEST* request = api.CreateEthMRequest(600);
        for (int i = 0; i < 600; i++)
            request->EthPackets[i].GetIntermediateBuffer()->m_dwDeviceFlags = i < 300 ? PACKET_FLAG.PACKET_FLAG_ON_SEND : PACKET_FLAG.PACKET_FLAG_ON_RECEIVE;
        request->dwPacketsSuccess = 600;
        Assert(api.SendPackets(request), "Sending failed.");
    }
    AssertEqual(300, NativeStub.AdapterPackets(), "Packets to the adapter");
    AssertEqual(300, NativeStub.MstcpPackets(), "Packets to MSTCP");
    Assert(NativeStub.LargestBatch() <= 256, "A batch was too large.");
});

Run("last error of a failed batch", api =>
{
    unsafe
    {
        ETH_M_REQUEST* request = api.CreateEthMRequest(257);
        request->dwPacketsSuccess = 257;
        NativeStub.FailSend(0);
        Assert(!api.SendPackets(request), "The failure was not returned.");
        AssertEqual(21, Marshal.GetLastWin32Error(), "The last error");
        AssertEqual(257, NativeStub.MstcpPackets(), "Packets to MSTCP");
    }
});

Run("last error of a failed direction", api =>
{
    unsafe
    {
        // MSTCP is first and fails, the adapter succeeds.
        ETH_M_REQUEST* request = api.CreateEthMRequest(2);
        request->EthPackets[0].GetIntermediateBuffer()->m_dwDeviceFlags = PACKET_FLAG.PACKET_FLAG_ON_SEND;
        request->dwPacketsSuccess = 2;
        NativeStub.FailSend(0);
        Assert(!api.SendPackets(request), "The failure was not returned.");
        AssertEqual(21, Marshal.GetLastWin32Error(), "The last error");

        // The adapter is first, both fail with a different error.
        NativeStub.FailSend(2);
        IntPtr[] buffers = [request->EthPackets[0].Buffer, request->EthPackets[1].Buffer];
        Assert(!api.SendPacketsUnsorted(buffers, 2, out _), "The failure was not returned.");
        AssertEqual(21, Marshal.GetLastWin32Error(), "The last unsorted error");
    }
});

Run("unsorted count after a failure", api =>
{
    unsafe
    {
        INTERMEDIATE_BUFFER* sent = api.CreateIntermediateBuffer(), received = api.CreateIntermediateBuffer();
        sent->m_dwDeviceFlags = PACKET_FLAG.PACKET_FLAG_ON_SEND;
        received->m_dwDeviceFlags = PACKET_FLAG.PACKET_FLAG_ON_RECEIVE;
        Assert(!api.SendPacketsUnsorted([(IntPtr)sent, (IntPtr)received], 2, out uint count), "The failure was not returned.");
        AssertEqual(1u, count, "The number of packets");
    }
});

Run("zero multiple request", api =>
{
    unsafe
    {
        ETH_M_REQUEST* request = api.CreateEthMRequest(2);
        IntPtr buffer = request->EthPackets[1].Buffer;
        ((INTERMEDIATE_BUFFER*)buffer)->m_Length = 5;
        api.ZeroObject(request);
        AssertEqual(2u, request->dwPacketsNumber, "The number of packets");
        AssertEqual(buffer, request->EthPackets[1].Buffer, "The buffer");
        AssertEqual(0u, ((INTERMEDIATE_BUFFER*)buffer)->m_Length, "The length");
    }
});

Run("zero requests without a buffer", api =>
{
    unsafe
    {
        ETH_M_REQUEST* multiple = api.CreateEthMRequest(2);
        multiple->EthPackets[0].Buffer = IntPtr.Zero;
        multiple->EthPackets[1].GetIntermediateBuffer()->m_Length = 5;
        api.ZeroObject(multiple);
        AssertEqual(0u, multiple->EthPackets[1].GetIntermediateBuffer()->m_Length, "The length");

        ETH_REQUEST* single = api.CreateEthRequest();
        single->EthPacket.Buffer = IntPtr.Zero;
        api.ZeroObject(single);
    }
});

Run("fast i/o failure keeps registered sections", api =>
{
    NativeStub.FailSection(2);
    unsafe
    {
        Assert(!api.InitializeFastIo(4, 3, out FAST_IO_SECTION* section, out FAST_IO_SECTION*[] secondary), "The failure was not returned.");
        Assert(section == null && secondary == null, "Sections were returned.");
    }
    AssertEqual(2, NativeStub.Sections(), "Registered sections");
    api.Dispose();
    Assert(!NativeStub.FreedRegisteredSection(), "A registered section was freed before closing the driver.");
});

Run("fast i/o after reopen", api =>
{
    unsafe
    {
        Assert(api.InitializeFastIo(4, out FAST_IO_SECTION* before, out _), "Initializing failed.");
        api.Reopen();
        Assert(api.InitializeFastIo(4, out FAST_IO_SECTION* after, out _), "Initializing after reopening failed.");
        Assert(before != after, "The unregistered section was returned.");
    }
    AssertEqual(2, NativeStub.Sections(), "Registered sections");
    api.Dispose();
    api.Dispose();
    Assert(!NativeStub.FreedRegisteredSection(), "A registered section was freed before closing the driver.");
});

foreach (bool closeHandle in new[] { false, true })
{
    Run($"fast i/o after closing the {(closeHandle ? "handle" : "driver")}", api =>
    {
        IntPtr before;
        unsafe
        {
            Assert(api.InitializeFastIo(4, out FAST_IO_SECTION* section, out _), "Initializing failed.");
            before = (IntPtr)section;
        }

        if (closeHandle)
            api.Handle.Close();
        else
            api.Close();
        AssertEqual(0, NativeStub.OpenHandles(), "Open handles");
        AssertFastIoIsRejected(api);
        Assert(NativeStub.IsAllocated(before), "The section was freed before disposing.");

        api.Reopen();
        unsafe
        {
            Assert(api.InitializeFastIo(4, out FAST_IO_SECTION* after, out _), "Initializing after reopening failed.");
            Assert(before != (IntPtr)after, "The unregistered section was returned.");
        }
        AssertEqual(2, NativeStub.Sections(), "Registered sections");
    });

    Run($"fast i/o after closing the {(closeHandle ? "handle" : "driver")} during a native call", api =>
    {
        // The native handle stays open until the call returns.
        RunDuringNativeCall(() => api.GetNativeVersion(), () =>
        {
            if (closeHandle)
                api.Handle.Close();
            else
                api.Close();
            AssertEqual(1, NativeStub.OpenHandles(), "Open handles during the call");
            AssertFastIoIsRejected(api);
            AssertEqual(0, NativeStub.Sections(), "Registered sections during the call");
        }, true);
        AssertEqual(0, NativeStub.OpenHandles(), "Open handles");

        api.Reopen();
        unsafe
        {
            Assert(api.InitializeFastIo(4, out FAST_IO_SECTION* _, out FAST_IO_SECTION* _), "Initializing after reopening failed.");
        }
    });
}

foreach (bool closeHandle in new[] { false, true })
{
    Run($"events after closing the {(closeHandle ? "handle" : "driver")} during a native call", api =>
    {
        using var waitHandle = new ManualResetEvent(false);
        NetworkAdapter adapter = Adapter(api);
        RunDuringNativeCall(() => api.GetNativeVersion(), () =>
        {
            if (closeHandle)
                api.Handle.Close();
            else
                api.Close();
            AssertEqual(1, NativeStub.OpenHandles(), "Open handles during the call");
            AssertEqual("", AcceptedEvents(api, adapter, waitHandle), "Accepted events during the call");
            AssertEqual(0, NativeStub.Events(), "Registered events during the call");
            Assert(api.ResetPacketEvent(adapter) && api.ResetHwPacketFilterEvent(adapter), "Resetting the events during the call failed.");
        }, true);
        AssertEqual(0, NativeStub.OpenHandles(), "Open handles");
        AssertEqual("", AcceptedEvents(api, adapter, waitHandle), "Accepted events after the call");

        api.Reopen();
        AssertEqual(7, AcceptedEvents(api, adapter, waitHandle).Split(", ").Length, "Accepted events after reopening");
        AssertEqual(4, NativeStub.Events(), "Registered events after reopening");
        Assert(api.ResetPacketEvent(adapter) && api.ResetHwPacketFilterEvent(adapter), "Resetting the events failed.");
        AssertEqual(2, NativeStub.Events(), "Registered events after resetting");
    });
}

foreach (bool closeHandle in new[] { false, true })
{
    Run($"calls after closing the {(closeHandle ? "handle" : "driver")} during a native call", api =>
    {
        NetworkAdapter adapter = Adapter(api);
        IntPtr packets, request;
        unsafe
        {
            ETH_M_REQUEST* ethMRequest = api.CreateEthMRequest(1);
            ethMRequest->dwPacketsSuccess = 1;
            packets = (IntPtr)ethMRequest;
            request = (IntPtr)api.CreateEthRequest();
        }

        uint count = 0;
        STATIC_FILTER filter = Filter(1);
        var calls = new Dictionary<string, Action>
        {
            ["GetNativeVersion"] = () => api.GetNativeVersion(),
            ["IsDriverLoaded"] = () => api.IsDriverLoaded(),
            ["GetBytesReturned"] = () => api.GetBytesReturned(),
            ["GetNetworkAdapters"] = () => api.GetNetworkAdapters(),
            ["GetNetworkAdapters by mode"] = () => api.GetNetworkAdapters(MSTCP_FLAGS.MSTCP_FLAG_NONE).ToArray(),
            ["GetAdapterMode"] = () => api.GetAdapterMode(adapter, out _),
            ["SetAdapterMode"] = () => api.SetAdapterMode(adapter, MSTCP_FLAGS.MSTCP_FLAG_NONE),
            ["ResetAdapterMode"] = () => api.ResetAdapterMode(adapter),
            ["ReadPacket"] = () => { unsafe { api.ReadPacket(ref *(ETH_REQUEST*)request); } },
            ["SendPacket"] = () => { unsafe { api.SendPacket(ref *(ETH_REQUEST*)request); } },
            ["ReadPackets"] = () => { unsafe { api.ReadPackets((ETH_M_REQUEST*)packets); } },
            ["SendPackets"] = () => { unsafe { api.SendPackets((ETH_M_REQUEST*)packets); } },
            ["ReadPacketsUnsorted"] = () => api.ReadPacketsUnsorted(new IntPtr[1], 1, ref count),
            ["SendPacketsUnsorted"] = () => { unsafe { api.SendPacketsUnsorted([((ETH_M_REQUEST*)packets)->EthPackets[0].Buffer], 1, out _); } },
            ["FlushAdapterPacketQueue"] = () => api.FlushAdapterPacketQueue(adapter),
            ["GetAdapterPacketQueueSize"] = () => api.GetAdapterPacketQueueSize(adapter),
            ["GetRasLinks"] = () => api.GetRasLinks(adapter),
            ["GetHwPacketFilter"] = () => api.GetHwPacketFilter(adapter, out _),
            ["SetPacketFilterTable"] = () => api.SetPacketFilterTable([filter]),
            ["GetPacketFilters"] = () => api.GetPacketFilters(out _),
            ["GetPacketFilterTable"] = () => api.GetPacketFilterTable(out _),
            ["GetPacketFilterTableSize"] = () => api.GetPacketFilterTableSize(),
            ["ResetPacketFilterTable"] = () => api.ResetPacketFilterTable(),
            ["AddStaticFilterBack"] = () => api.AddStaticFilterBack(ref filter),
            ["EnablePacketFilterCache"] = () => api.EnablePacketFilterCache(),
            ["GetIntermediateBufferPoolSize"] = () => api.GetIntermediateBufferPoolSize()
        };

        RunDuringNativeCall(() => api.GetNativeVersion(), () =>
        {
            if (closeHandle)
                api.Handle.Close();
            else
                api.Close();
            AssertEqual(1, NativeStub.OpenHandles(), "Open handles during the call");
            foreach ((string name, Action call) in calls.Select(x => (x.Key, x.Value)))
            {
                try
                {
                    AssertThrows<ObjectDisposedException>(call);
                }
                catch (Exception exception)
                {
                    throw new Exception($"{name}: {exception.Message}");
                }
            }
        }, true);

        api.Reopen();
        AssertEqual(NDISRD_VERSION, api.GetNativeVersion(), "Version after reopening");
    });
}

Run("dispose while the handle is in use", api =>
{
    IntPtr section, secondarySection, pinned;
    unsafe
    {
        Assert(api.InitializeFastIo(4, out FAST_IO_SECTION* primary, out FAST_IO_SECTION* secondary), "Initializing failed.");
        (section, secondarySection, pinned) = ((IntPtr)primary, (IntPtr)secondary, (IntPtr)api.CreateFastIOSection(4));
    }

    SafeFilterDriverHandle handle = api.Handle;
    bool added = false;
    handle.DangerousAddRef(ref added);
    api.Dispose();
    AssertEqual(1, NativeStub.OpenHandles(), "Open handles while in use");
    Assert(NativeStub.IsAllocated(section) && NativeStub.IsAllocated(secondarySection), "A registered section was freed before closing the driver.");
    Assert(api.GetPinnedArray(pinned) != null, "The pinned memory was freed.");

    handle.DangerousRelease();
    AssertEqual(0, NativeStub.OpenHandles(), "Open handles");
    Assert(!NativeStub.FreedRegisteredSection(), "A registered section was freed before closing the driver.");
    Assert(!NativeStub.IsAllocated(section) && !NativeStub.IsAllocated(secondarySection), "The sections were not freed.");
    AssertThrows<KeyNotFoundException>(() => api.GetPinnedArray(pinned));
});

Run("dispose while the handle before reopening is in use", api =>
{
    IntPtr section;
    unsafe
    {
        Assert(api.InitializeFastIo(4, out FAST_IO_SECTION* primary, out _), "Initializing failed.");
        section = (IntPtr)primary;
    }

    SafeFilterDriverHandle handle = api.Handle;
    bool added = false;
    handle.DangerousAddRef(ref added);
    api.Reopen();
    api.Dispose();
    Assert(NativeStub.IsAllocated(section), "A registered section was freed before closing the driver.");
    handle.DangerousRelease();
    Assert(!NativeStub.IsAllocated(section), "The section was not freed.");
});

Run("dispose while getting the filters", api =>
{
    api.SetPacketFilterTable([Filter(1), Filter(2), Filter(3)]);
    STATIC_FILTER[] filters = null;
    AssertMemoryIsKept(api, () => Assert(api.GetPacketFilters(out filters), "Getting the filters failed."));
    Assert(filters.Select(x => x.m_ulUniqueFilterId).SequenceEqual([1ul, 2ul, 3ul]), "The filters changed.");
});

Run("dispose while getting the filters and resetting their stats", api =>
{
    api.SetPacketFilterTable([Filter(1), Filter(2)]);
    STATIC_FILTER[] filters = null;
    AssertMemoryIsKept(api, () => Assert(api.GetPacketFiltersResetStats(out filters), "Getting the filters failed."));
    Assert(filters.Select(x => x.m_ulUniqueFilterId).SequenceEqual([1ul, 2ul]), "The filters changed.");
});

Run("dispose while setting the filters", api =>
    AssertMemoryIsKept(api, () => Assert(api.SetPacketFilterTable([Filter(1), Filter(2)]), "Setting the table failed.")));

Run("dispose while sending more packets than one batch", api =>
{
    IntPtr request;
    unsafe
    {
        ETH_M_REQUEST* packets = api.CreateEthMRequest(300);
        packets->dwPacketsSuccess = 300;
        request = (IntPtr)packets;
    }

    // The next batch is prepared after the first native call, but can't be sent anymore.
    AssertMemoryIsKept(api, () => AssertThrows<ObjectDisposedException>(() =>
    {
        unsafe
        {
            api.SendPackets((ETH_M_REQUEST*)request);
        }
    }));
    AssertEqual(256, NativeStub.MstcpPackets(), "Packets to MSTCP");
});

Run("dispose while sending a packet", api =>
{
    ETH_REQUEST request;
    unsafe
    {
        request = *api.CreateEthRequest();
    }
    AssertMemoryIsKept(api, () => Assert(api.SendPacket(ref request), "Sending failed."));
});

Run("dispose while sending unsorted packets", api =>
{
    IntPtr buffer;
    unsafe
    {
        INTERMEDIATE_BUFFER* packet = api.CreateIntermediateBuffer();
        packet->m_dwDeviceFlags = PACKET_FLAG.PACKET_FLAG_ON_SEND;
        buffer = (IntPtr)packet;
    }
    AssertMemoryIsKept(api, () => Assert(api.SendPacketsUnsorted([buffer], 1, out _), "Sending failed."));
});

foreach ((string name, int count, bool bothDirections, int sent) in new[] { ("batches", 300, false, 256), ("directions", 2, true, 1) })
{
    Run($"reopen between the {name} of a send", api =>
    {
        IntPtr request;
        unsafe
        {
            ETH_M_REQUEST* packets = api.CreateEthMRequest((uint)count);
            packets->dwPacketsSuccess = (uint)count;
            if (bothDirections)
                packets->EthPackets[0].GetIntermediateBuffer()->m_dwDeviceFlags = PACKET_FLAG.PACKET_FLAG_ON_SEND;
            request = (IntPtr)packets;
        }

        AssertStaysOnHandle(api, () =>
        {
            unsafe
            {
                api.SendPackets((ETH_M_REQUEST*)request);
            }
        });
        AssertEqual(sent, NativeStub.MstcpPackets() + NativeStub.AdapterPackets(), "Sent packets");

        unsafe
        {
            Assert(api.SendPackets((ETH_M_REQUEST*)request), "Sending after reopening failed.");
        }
    });
}

Run("reopen between the directions of an unsorted send", api =>
{
    IntPtr[] buffers = new IntPtr[2];
    unsafe
    {
        INTERMEDIATE_BUFFER* packet = api.CreateIntermediateBuffer();
        packet->m_dwDeviceFlags = PACKET_FLAG.PACKET_FLAG_ON_SEND;
        buffers[0] = (IntPtr)packet;
        buffers[1] = (IntPtr)api.CreateIntermediateBuffer();
    }
    AssertStaysOnHandle(api, () => api.SendPacketsUnsorted(buffers, 2, out _));
});

Run("reopen while getting the filters", api =>
{
    api.SetPacketFilterTable([Filter(1)]);
    foreach (Action method in new Action[]
             {
                 () => api.GetPacketFilters(out _), () => api.GetPacketFiltersResetStats(out _),
                 () => api.GetPacketFilterTable(out _), () => api.GetPacketFilterTableResetStats(out _)
             })
    {
        NativeStub.PauseTableSize();
        AssertStaysOnHandle(api, method);
    }
});

Run("adapters by mode", api =>
{
    Assert(api.GetNetworkAdapters(MSTCP_FLAGS.MSTCP_FLAG_NONE).Select(x => (int)x.Handle).SequenceEqual([1, 3]), "Other adapters were returned.");

    using IEnumerator<NetworkAdapter> adapters = api.GetNetworkAdapters(MSTCP_FLAGS.MSTCP_FLAG_NONE).GetEnumerator();
    Assert(adapters.MoveNext(), "No adapter was returned.");
    api.Reopen();
    AssertThrows<ObjectDisposedException>(() => adapters.MoveNext());
});

Run("create after dispose while the memory is in use", api =>
{
    IntPtr single, multiple;
    unsafe
    {
        single = (IntPtr)api.CreateEthRequest();
        multiple = (IntPtr)api.CreateEthMRequest(1);
    }
    api.SetPacketFilterTable([Filter(1)]);

    // The paused call still uses the memory. If others could start using it as well, it might never be freed.
    RunDuringNativeCall(() => api.GetPacketFilters(out _), () =>
    {
        api.Dispose();
        unsafe
        {
            AssertThrows<ObjectDisposedException>(() => api.CreateIntermediateBuffer());
            AssertThrows<ObjectDisposedException>(() => api.CreateFastIOSection(1));
            AssertThrows<ObjectDisposedException>(() => api.CreateEthRequest());
            AssertThrows<ObjectDisposedException>(() => api.CreateEthMRequest(1));
            AssertThrows<ObjectDisposedException>(() => api.CreateStaticFilterTable(1));
            AssertThrows<ObjectDisposedException>(() => api.CreatePacketOidData(1, [1]));
            AssertThrows<ObjectDisposedException>(() => api.CloneObject((ETH_REQUEST*)single));
            AssertThrows<ObjectDisposedException>(() => api.CloneObject((ETH_M_REQUEST*)multiple));
        }
        Assert(IsPinned(api, single) && IsPinned(api, multiple), "The memory was freed while it was still in use.");
    }, true);

    Assert(!IsPinned(api, single) && !IsPinned(api, multiple), "The memory was not freed.");
});

Run("freed memory after dispose", api =>
{
    unsafe
    {
        ETH_REQUEST* single = api.CreateEthRequest();
        ETH_M_REQUEST* multiple = api.CreateEthMRequest(2);
        multiple->dwPacketsSuccess = 2;
        Assert(api.SendPackets(multiple), "Sending failed.");

        // The arrays stand in for memory that is used for something else once it's freed.
        IntPtr[] pointers = [(IntPtr)single, (IntPtr)multiple, NativeStub.LastBuffer()];
        byte[][] arrays = pointers.Select(api.GetPinnedArray).ToArray();
        NDISRD_ETH_Packet[] packets = multiple->EthPackets.ToArray();
        api.Dispose();
        foreach (byte[] array in arrays)
            array.AsSpan().Fill(0xFF);

        // Keeps the addresses valid, as these methods get pointers to the arrays.
        fixed (byte* singlePointer = arrays[0], multiplePointer = arrays[1])
        {
            api.DisposeObject((ETH_REQUEST*)singlePointer);
            api.DisposeObject((ETH_M_REQUEST*)multiplePointer);
            IntPtr multipleAddress = (IntPtr)multiplePointer;
            AssertThrows<ObjectDisposedException>(() => api.SendPackets((ETH_M_REQUEST*)multipleAddress, packets));
        }

        Assert(arrays.All(array => array.All(x => x == 0xFF)), "Freed memory was changed.");
    }
});

Run("oid data by reference after dispose", api =>
{
    unsafe
    {
        byte[] array = api.GetPinnedArray((IntPtr)api.CreatePacketOidData(1, [1]));
        api.Dispose();

        // Stands in for memory that is used for something else once it's freed, which isn't a valid length.
        array.AsSpan().Fill(0xFF);
        fixed (byte* pointer = array)
        {
            IntPtr address = (IntPtr)pointer;
            AssertThrows<ObjectDisposedException>(() => api.NdisrdRequest(ref *(PACKET_OID_DATA*)address, false));
        }
    }
});

Run("reopen after dispose", api =>
{
    api.Reopen();
    api.Dispose();
    AssertThrows<ObjectDisposedException>(api.Reopen);
    AssertEqual(0, NativeStub.OpenHandles(), "Open handles");
});

Run("dispose while reopening", api =>
{
    RunDuringNativeCall(api.Reopen, api.Dispose);
    AssertEqual(0, NativeStub.OpenHandles(), "Open handles");
    AssertThrows<ObjectDisposedException>(api.Reopen);
});

Run("dispose while initializing fast i/o", api =>
{
    IntPtr section = IntPtr.Zero, secondarySection = IntPtr.Zero;
    RunDuringNativeCall(() =>
    {
        unsafe
        {
            Assert(api.InitializeFastIo(4, out FAST_IO_SECTION* primary, out FAST_IO_SECTION* secondary), "Initializing failed.");
            (section, secondarySection) = ((IntPtr)primary, (IntPtr)secondary);
        }
    }, api.Dispose);
    AssertEqual(0, NativeStub.OpenHandles(), "Open handles");
    Assert(!NativeStub.FreedRegisteredSection(), "A registered section was freed before closing the driver.");
    Assert(!NativeStub.IsAllocated(section) && !NativeStub.IsAllocated(secondarySection), "The sections were not freed.");
    AssertThrows<ObjectDisposedException>(() =>
    {
        unsafe
        {
            api.InitializeFastIo(4, out FAST_IO_SECTION* _, out FAST_IO_SECTION* _);
        }
    });
});

Run("release the previous handle while reopening", api =>
{
    // Releasing the previous handle closes it on this thread, which must not wait for the thread that is reopening.
    SafeFilterDriverHandle handle = api.Handle;
    bool added = false;
    handle.DangerousAddRef(ref added);
    RunDuringNativeCall(api.Reopen, () =>
    {
        handle.DangerousRelease();
        AssertEqual(0, NativeStub.OpenHandles(), "Open handles while reopening");
    }, true);
    api.Dispose();
    AssertEqual(0, NativeStub.OpenHandles(), "Open handles");
});

Run("created fast i/o section is zeroed", api =>
{
    unsafe
    {
        // Fill and release arrays first, so stale memory is likely to be reused.
        for (int i = 0; i < 50; i++)
        {
            IntPtr pointer = (IntPtr)api.CreateFastIOSection(64);
            byte[] bytes = api.GetPinnedArray(pointer);
            Assert(bytes.All(x => x == 0), "The section has stale data.");
            bytes.AsSpan().Fill(0xFF);
            api.DisposeObject(pointer);
            GC.Collect();
        }
    }
});

Run("OID data of a local variable", api =>
{
    var guarded = new GuardedOidData { Before = ulong.MaxValue, After = ulong.MaxValue };

    guarded.Request.SetData(0x0807060504030201ul);
    Assert(api.NdisrdRequest(ref guarded.Request, true), "Setting failed.");
    byte[] native = new byte[1000];
    AssertEqual(8, NativeStub.OidData(native), "The native length");
    Assert(native.AsSpan(0, 8).SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }), "The native data changed.");

    guarded.Request.SetData(new byte[PACKET_OID_DATA.DataCapacity]);
    Assert(api.NdisrdRequest(ref guarded.Request, false), "Querying failed.");
    Assert(guarded.Request.GetData().All(x => x == 0xAB), "The reply was not returned.");

    AssertThrows<ArgumentException>(() => new PACKET_OID_DATA().SetData(new byte[PACKET_OID_DATA.DataCapacity + 1]));
    AssertThrows<ArgumentException>(() =>
    {
        var request = new PACKET_OID_DATA { Length = PACKET_OID_DATA.DataCapacity + 1 };
        api.NdisrdRequest(ref request, false);
    });
    AssertThrows<ArgumentException>(() =>
    {
        var request = new PACKET_OID_DATA { Length = PACKET_OID_DATA.DataCapacity + 1 };
        NdisrdRequest(api.Handle, ref request, false);
    });

    Assert(guarded.Before == ulong.MaxValue && guarded.After == ulong.MaxValue, "Neighbouring memory was overwritten.");
});

Run("allocated OID data", api =>
{
    AssertEqual(IntPtr.Size + 8, PACKET_OID_DATA.SizeOfHeader, "The size of the header");
    byte[] data = Enumerable.Range(0, 1000).Select(x => (byte)x).ToArray();
    unsafe
    {
        PACKET_OID_DATA* request = api.CreatePacketOidData(5, data);
        AssertEqual(5u, request->Oid, "The OID");
        Assert(api.NdisrdRequest(request, true), "Setting failed.");
        byte[] native = new byte[1000];
        AssertEqual(1000, NativeStub.OidData(native), "The native length");
        Assert(native.AsSpan().SequenceEqual(data), "The native data changed.");
        Assert(api.NdisrdRequest(request, false) && request->GetData().All(x => x == 0xAB), "The reply was not returned.");
        api.DisposeObject(request);
    }
});

Run("reuse a short OID data allocation", api =>
{
    unsafe
    {
        PACKET_OID_DATA* request = api.CreatePacketOidData(5, new byte[4]);
        AssertEqual(4u, request->Length, "The length");
        Assert(api.GetPinnedArray((IntPtr)request).Length >= sizeof(PACKET_OID_DATA), "The allocation is smaller than the structure.");

        byte[] data = Enumerable.Range(0, PACKET_OID_DATA.DataCapacity).Select(x => (byte)x).ToArray();
        request->SetData(data);
        Assert(api.NdisrdRequest(request, true), "Setting failed.");
        byte[] native = new byte[1000];
        AssertEqual(data.Length, NativeStub.OidData(native), "The native length");

        PACKET_OID_DATA copy = *request;
        Assert(copy.GetData().SequenceEqual(data), "The copy changed.");
        api.DisposeObject(request);
    }
});

Run("ANSI friendly name", _ =>
{
    NetworkAdapter adapter = Adapter();
    char[] expected = new char[64];
    NativeStub.FriendlyName(expected, expected.Length);
    AssertEqual(new string(expected).TrimEnd('\0'), adapter.FriendlyName, "The name");
});

Console.WriteLine($"{tests - failures}/{tests} tests passed.");
return failures == 0 ? 0 : 1;

static STATIC_FILTER Filter(ulong id)
{
    var filter = new STATIC_FILTER
    {
        m_FilterAction = FILTER_PACKET_ACTION.FILTER_PACKET_PASS_RDR,
        m_ValidFields = STATIC_FILTER_FIELDS.NETWORK_LAYER_VALID | STATIC_FILTER_FIELDS.FILTER_ID_VALID,
        m_ulUniqueFilterId = id
    };
    filter.m_NetworkFilter.m_dwUnionSelector = FILTER_SELECT_FLAGS.IPV4;
    filter.m_NetworkFilter.m_IPv4.m_DestAddress.m_IpSubnet = new IP_SUBNET_V4(new IPAddress([10, 0, 0, (byte)id]), IPAddress.Broadcast);
    return filter;
}

static NetworkAdapter Adapter(NdisApi api = null) =>
    new(IntPtr.Zero, Encoding.ASCII.GetBytes("\\DEVICE\\{0}\0"), NDIS_MEDIUM.NdisMedium802_3, new byte[6], 1500, api);

// Calls each public method that registers an event and returns the names of those that don't report a closed driver.
static string AcceptedEvents(NdisApi api, NetworkAdapter adapter, WaitHandle waitHandle)
{
    SafeWaitHandle safeWaitHandle = waitHandle.SafeWaitHandle;
    var methods = new Dictionary<string, Func<bool>>
    {
        ["SetPacketEvent(WaitHandle)"] = () => api.SetPacketEvent(adapter, waitHandle),
        ["SetPacketEvent(SafeWaitHandle)"] = () => api.SetPacketEvent(adapter, safeWaitHandle),
        ["SetPacketEvent(IntPtr)"] = () => api.SetPacketEvent(adapter, safeWaitHandle.DangerousGetHandle()),
        ["NetworkAdapter.SetPacketEvent"] = () => adapter.SetPacketEvent(waitHandle),
        ["SetWanEvent"] = () => api.SetWanEvent(safeWaitHandle),
        ["SetAdapterListChangeEvent"] = () => api.SetAdapterListChangeEvent(safeWaitHandle),
        ["SetHwPacketFilterEvent"] = () => api.SetHwPacketFilterEvent(adapter, safeWaitHandle)
    };

    var accepted = new List<string>();
    foreach ((string name, Func<bool> method) in methods)
    {
        try
        {
            Assert(method(), $"{name} failed.");
            accepted.Add(name);
        }
        catch (ObjectDisposedException)
        { }
    }
    return string.Join(", ", accepted);
}

// Checks each public method that registers sections.
static unsafe void AssertFastIoIsRejected(NdisApi api)
{
    AssertThrows<ObjectDisposedException>(() => api.InitializeFastIo(4, out FAST_IO_SECTION* _, out FAST_IO_SECTION* _));
    AssertThrows<ObjectDisposedException>(() => api.InitializeFastIo(4, 2, out FAST_IO_SECTION* _, out FAST_IO_SECTION*[] _));

    IntPtr section = (IntPtr)api.CreateFastIOSection(1);
    AssertThrows<ObjectDisposedException>(() => api.InitializeFastIo((FAST_IO_SECTION*)section, (uint)FAST_IO_SECTION.SizeOfHeader));
    AssertThrows<ObjectDisposedException>(() => api.AddSecondaryFastIo((FAST_IO_SECTION*)section, (uint)FAST_IO_SECTION.SizeOfHeader));
}

// Disposes during the native call of the action and checks that the buffer of that call isn't freed before the action is done.
static void AssertMemoryIsKept(NdisApi api, Action action)
{
    IntPtr buffer = IntPtr.Zero;
    bool? isKept = null;
    RunDuringNativeCall(action, () =>
    {
        buffer = NativeStub.LastBuffer();
        Assert(IsPinned(api, buffer), "The buffer doesn't belong to the instance.");

        // The native handle closes as soon as the call returns. This runs after the action that the instance added itself.
        Action checkMemory = () => isKept = IsPinned(api, buffer);
        typeof(SafeFilterDriverHandle).GetMethod("RunAfterRelease", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(api.Handle, [checkMemory]);
        api.Dispose();
        Assert(isKept == null, "The handle was closed during the call.");
    }, true);

    Assert(isKept == true, "The memory was freed while it was still in use.");
    Assert(!IsPinned(api, buffer), "The memory was not freed.");
    AssertEqual(0, NativeStub.OpenHandles(), "Open handles");
}

// Reopens during the first native call of the action and checks that the action doesn't continue on the new handle.
static void AssertStaysOnHandle(NdisApi api, Action action)
{
    RunDuringNativeCall(() => AssertThrows<ObjectDisposedException>(action), api.Reopen, true);
    AssertEqual(1, NativeStub.OpenHandles(), "Open handles");
}

static bool IsPinned(NdisApi api, IntPtr pointer)
{
    try
    {
        return api.GetPinnedArray(pointer) != null;
    }
    catch (KeyNotFoundException)
    {
        return false;
    }
}

// Pauses the first action inside its native call and starts the second action meanwhile.
static void RunDuringNativeCall(Action first, Action second, bool secondMustFinish = false)
{
    using ManualResetEvent paused = new(false), resume = new(false);
    NativeStub.Pause(paused.SafeWaitHandle, resume.SafeWaitHandle);
    Task firstTask = Task.Run(first);
    Assert(paused.WaitOne(5000), "The native call was not reached.");

    // The second action can have to wait for the first, so this continues after a while.
    Task secondTask = Task.Run(second);
    bool finished = Task.WaitAny([secondTask], secondMustFinish ? 5000 : 500) == 0;
    resume.Set();
    Assert(Task.WaitAll([firstTask, secondTask], 5000), "The actions are blocked.");
    Assert(finished || !secondMustFinish, "The second action waited for the first.");
}

static int Offset<T>(string field) => (int)Marshal.OffsetOf<T>(field);

static void AssertIds(params ulong[] ids)
{
    for (int i = 0; i < ids.Length; i++)
        AssertEqual(ids[i], NativeStub.FilterId(i), $"Native filter {i}");
}

static void AssertEqual<T>(T expected, T actual, string message)
{
    if (!Equals(expected, actual))
        throw new Exception($"{message}: expected {expected}, got {actual}.");
}

static void AssertThrows<T>(Action action) where T : Exception
{
    try
    {
        action();
    }
    catch (T)
    {
        return;
    }
    throw new Exception($"Expected {typeof(T).Name}.");
}

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new Exception(message);
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct GuardedOidData
{
    public ulong Before;
    public PACKET_OID_DATA Request;
    public ulong After;
}

internal static class NativeStub
{
    [DllImport("ndisapi.dll", EntryPoint = "TestOidData")]
    internal static extern int OidData([Out] byte[] data);

    [DllImport("ndisapi.dll", EntryPoint = "TestReset")]
    internal static extern void Reset();

    [DllImport("ndisapi.dll", EntryPoint = "TestFriendlyName", CharSet = CharSet.Unicode)]
    internal static extern void FriendlyName([Out] char[] name, int length);

    [DllImport("ndisapi.dll", EntryPoint = "TestLayout")]
    internal static extern int Layout(int index);

    [DllImport("ndisapi.dll", EntryPoint = "TestFilterId")]
    internal static extern ulong FilterId(int index);

    [DllImport("ndisapi.dll", EntryPoint = "TestFilterDestination")]
    internal static extern uint FilterDestination(int index);

    [DllImport("ndisapi.dll", EntryPoint = "TestFilterIcmp")]
    internal static extern uint FilterIcmp(int index);

    [DllImport("ndisapi.dll", EntryPoint = "TestAdapterPackets")]
    internal static extern int AdapterPackets();

    [DllImport("ndisapi.dll", EntryPoint = "TestMstcpPackets")]
    internal static extern int MstcpPackets();

    [DllImport("ndisapi.dll", EntryPoint = "TestLargestBatch")]
    internal static extern int LargestBatch();

    [DllImport("ndisapi.dll", EntryPoint = "TestSections")]
    internal static extern int Sections();

    [DllImport("ndisapi.dll", EntryPoint = "TestEvents")]
    internal static extern int Events();

    [DllImport("ndisapi.dll", EntryPoint = "TestFailSection")]
    internal static extern void FailSection(int index);

    [DllImport("ndisapi.dll", EntryPoint = "TestFailSend")]
    internal static extern void FailSend(int index);

    [DllImport("ndisapi.dll", EntryPoint = "TestPause")]
    internal static extern void Pause(SafeWaitHandle paused, SafeWaitHandle resume);

    [DllImport("ndisapi.dll", EntryPoint = "TestPauseTableSize")]
    internal static extern void PauseTableSize();

    [DllImport("ndisapi.dll", EntryPoint = "TestLastBuffer")]
    internal static extern IntPtr LastBuffer();

    [DllImport("ndisapi.dll", EntryPoint = "TestOpenHandles")]
    internal static extern int OpenHandles();

    [DllImport("ndisapi.dll", EntryPoint = "TestIsAllocated")]
    internal static extern bool IsAllocated(IntPtr memory);

    [DllImport("ndisapi.dll", EntryPoint = "TestFreedRegisteredSection")]
    internal static extern bool FreedRegisteredSection();
}
