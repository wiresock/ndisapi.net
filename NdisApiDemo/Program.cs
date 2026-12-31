// ----------------------------------------------
// <copyright file="Program.cs" company="NT Kernel">
//    Copyright (c) NT Kernel Resources / Contributors
//                      All Rights Reserved.
//                    http://www.ntkernel.com
//                      ndisrd@ntkernel.com
// </copyright>
// ----------------------------------------------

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

		//Task t1 = Task.Factory.StartNew(() => PassThruUnsortedThread(filter, waitHandles, waitHandlesAutoResetEvents));
		Task t1 = Task.Factory.StartNew(() => PassThruThread(filter, waitHandles, networkAdapters, waitHandlesAutoResetEvents));
		t1.Wait();

		Console.Read();
	}

	/// <summary>
	/// Starts a pass thru thread.
	/// </summary>
	/// <param name="filter">The filter.</param>
	/// <param name="waitHandles">The wait handles.</param>
	/// <param name="networkAdapters">The network adapters.</param>
	/// <param name="waitHandlesManualResetEvents">The wait handles manual reset events.</param>
	private static unsafe void PassThruThread(NdisApi filter, WaitHandle[] waitHandles, IReadOnlyList<NetworkAdapter> networkAdapters, IReadOnlyList<AutoResetEvent> waitHandlesManualResetEvents)
	{
		NdisApiDotNet.Native.NdisApi.ETH_M_REQUEST* ethPackets = filter.CreateEthMRequest(32);

		while (true)
		{
			int handle = WaitHandle.WaitAny(waitHandles);
			ethPackets->hAdapterHandle = networkAdapters[handle].Handle;

			while (filter.ReadPackets(ethPackets))
			{
				Span<NdisApiDotNet.Native.NdisApi.NDISRD_ETH_Packet> packets = ethPackets->EthPackets;
				for (int i = 0; i < ethPackets->dwPacketsSuccess; i++)
				{
					EthernetPacket ethPacket = packets[i].GetEthernetPacket(filter);
					if (ethPacket.PayloadPacket is IPv4Packet iPv4Packet)
					{
						if (iPv4Packet.PayloadPacket is TcpPacket tcpPacket)
						{
							//Console.WriteLine($"{iPv4Packet.SourceAddress}:{tcpPacket.SourcePort} -> {iPv4Packet.DestinationAddress}:{tcpPacket.DestinationPort}.");
						}
					}
				}

				filter.SendPackets(ethPackets);
			}
		}
	}

	/// <summary>
	/// Starts a pass thru thread.
	/// </summary>
	/// <param name="filter">The filter.</param>
	/// <param name="waitHandles">The wait handles.</param>
	/// <param name="waitHandlesManualResetEvents">The wait handles manual reset events.</param>
	private static unsafe void PassThruUnsortedThread
	(
		NdisApi filter,
		WaitHandle[] waitHandles,
		IReadOnlyList<AutoResetEvent> waitHandlesManualResetEvents)
	{
		const int bufferSize = 32;

		var buffers = new IntPtr[bufferSize];
		for (int i = 0; i < buffers.Length; i++)
		{
			buffers[i] = (IntPtr)filter.CreateIntermediateBuffer();
		}

		while (true)
		{
			WaitHandle.WaitAny(waitHandles);
			uint packetsSuccess = 0;

			while (filter.ReadPacketsUnsorted(buffers, bufferSize, ref packetsSuccess))
			{
				for (int i = 0; i < packetsSuccess; i++)
				{
					EthernetPacket ethPacket = buffers[i].GetEthernetPacket(filter);
					if (ethPacket.PayloadPacket is IPv4Packet iPv4Packet)
					{
						if (iPv4Packet.PayloadPacket is TcpPacket tcpPacket)
						{
							//Console.WriteLine($"{iPv4Packet.SourceAddress}:{tcpPacket.SourcePort} -> {iPv4Packet.DestinationAddress}:{tcpPacket.DestinationPort}.");
						}
					}
				}

				if (packetsSuccess > 0)
				{
					filter.SendPacketsUnsorted(buffers, packetsSuccess, out uint numPacketsSuccess);
				}
			}
		}
	}
}