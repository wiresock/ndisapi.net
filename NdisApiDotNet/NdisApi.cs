// ----------------------------------------------
// <copyright file="NdisApi.cs" company="NT Kernel">
//    Copyright (c) NT Kernel Resources / Contributors
//                      All Rights Reserved.
//                    http://www.ntkernel.com
//                      ndisrd@ntkernel.com
// </copyright>
// ----------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using NdisApiDotNet.Native;

namespace NdisApiDotNet;

#if NETCOREAPP
[System.Runtime.CompilerServices.SkipLocalsInit]
#endif
public unsafe class NdisApi : IDisposable
{
	private const int EthMRequestPacketSize = 256;

	private readonly ArrayPool<IntPtr> _arrayPool;
	private readonly byte[] _driverNameBytes;
	private readonly Native.NdisApi.ETH_M_REQUEST* _ethPacketsToAdapter;
	private readonly Native.NdisApi.ETH_M_REQUEST* _ethPacketsToMstcp;
	private readonly List<IntPtr> _fastIOSectionMemory = new();

	// Held while the handle, the fast i/o sections or the events change. This can wait for the driver, so never take it in ReleaseMemory: that runs on
	// whichever thread stops using the handle last.
	private readonly object _lifecycleLock = new();
	private readonly object _lock = new();
	private readonly PinnedManagedArrayAllocator<byte> _pinnedManagedArrayAllocator;
	private Native.NdisApi.FAST_IO_SECTION* _fastIOSection;
	private int _fastIOSectionNumberOfPackets;
	private volatile bool _isDisposed;
	private int _memoryUsers = 1;
	private Native.NdisApi.FAST_IO_SECTION*[] _secondaryFastIOSections;

	/// <summary>
	/// Initializes a new instance of the <see cref="NdisApi" /> class.
	/// </summary>
	/// <param name="handle">The filter driver handle.</param>
	/// <param name="driverNameBytes">The driver name bytes.</param>
	/// <param name="maxPacketSize">The maximum packet size in bytes.</param>
	protected NdisApi(SafeFilterDriverHandle handle, byte[] driverNameBytes, int maxPacketSize)
	{
		_driverNameBytes = driverNameBytes;

		_arrayPool = ArrayPool<IntPtr>.Create();
		_pinnedManagedArrayAllocator = new PinnedManagedArrayAllocator<byte>();

		_ethPacketsToMstcp = CreateEthMRequest(EthMRequestPacketSize);
		_ethPacketsToAdapter = CreateEthMRequest(EthMRequestPacketSize);

		SetHandle(handle);
		MaxPacketSize = maxPacketSize;
		IntermediateBufferSize = Native.NdisApi.INTERMEDIATE_BUFFER.SizeOfHeader + maxPacketSize;
	}

	/// <summary>
	/// Gets the handle to the filter driver.
	/// </summary>
	// Reopen replaces the handle, so methods with more than one native call have to read it once to not continue on the new one.
	// Native calls use ThrowIfClosing, except for resetting events, which still has to work while closing waits for another thread.
	public SafeFilterDriverHandle Handle { get; private set; }

	/// <summary>
	/// Gets the size of the intermediate buffer in bytes.
	/// </summary>
	public int IntermediateBufferSize { get; }

	/// <summary>
	/// Gets the maximum size of a packet in bytes.
	/// </summary>
	public int MaxPacketSize { get; }

	/// <inheritdoc />
	public virtual void Dispose()
	{
		lock (_lifecycleLock)
		{
			if (_isDisposed)
				return;

			_isDisposed = true;

			DetachFastIOSections();

			Handle.Dispose();
			ReleaseMemory();
		}
	}

	/// <summary>
	/// Sets the handle and keeps the memory of this instance until it is closed.
	/// </summary>
	/// <param name="handle">The handle.</param>
	private void SetHandle(SafeFilterDriverHandle handle)
	{
		Handle = handle;

		// An invalid handle is never released.
		if (handle.IsInvalid)
			return;

		Interlocked.Increment(ref _memoryUsers);
		handle.RunAfterRelease(ReleaseMemory);
	}

	/// <summary>
	/// Frees the memory once this instance is disposed and all of its handles are closed.
	/// </summary>
	/// <remarks>
	/// The driver writes to registered fast i/o sections until the native handle is closed, which can be later than <see cref="Dispose" />
	/// if another thread still uses the handle. The pinned arrays are included, as these can be registered or in use by that thread as well.
	/// Methods that use the memory outside of a native call have to keep it with <see cref="UseMemory" />, as the handle only protects the call itself.
	/// </remarks>
	private void ReleaseMemory()
	{
		if (Interlocked.Decrement(ref _memoryUsers) != 0)
			return;

		_pinnedManagedArrayAllocator.Dispose();

		foreach (IntPtr fastIOSection in _fastIOSectionMemory)
			Marshal.FreeHGlobal(fastIOSection);

		_fastIOSectionMemory.Clear();
	}

	/// <summary>
	/// Keeps the memory of this instance until the result is disposed, also if another thread disposes this instance meanwhile.
	/// </summary>
	/// <returns>The <see cref="MemoryUser" />.</returns>
	/// <exception cref="ObjectDisposedException">This instance is disposed.</exception>
	private MemoryUser UseMemory()
	{
		return TryAddMemoryUser() ? new MemoryUser(this) : throw new ObjectDisposedException(nameof(NdisApi));
	}

	/// <summary>
	/// Adds a user of the memory, which has to call <see cref="ReleaseMemory" />.
	/// </summary>
	/// <returns><c>true</c> if added, <c>false</c> if this instance is disposed.</returns>
	/// <remarks>The existing users keep the memory after disposing. New ones are refused, as the memory would never be freed if these keep overlapping.</remarks>
	private bool TryAddMemoryUser()
	{
		int memoryUsers = Volatile.Read(ref _memoryUsers);

		while (memoryUsers != 0 && !_isDisposed)
		{
			int previousMemoryUsers = Interlocked.CompareExchange(ref _memoryUsers, memoryUsers + 1, memoryUsers);
			if (previousMemoryUsers == memoryUsers)
				return true;

			memoryUsers = previousMemoryUsers;
		}

		return false;
	}

    /// <summary>
    /// Opens the filter driver.
    /// </summary>
    /// <param name="driverName">The name of the driver.</param>
    /// <param name="useLegacyEncoding">If set to <c>true</c>, uses legacy driver name encoding.</param>
    /// <param name="maxPacketSize">The maximum packet size in bytes, defaults to <see cref="Native.NdisApi.MAX_ETHER_FRAME" />.</param>
    /// <returns><see cref="NdisApi" />.</returns>
    public static NdisApi Open(string driverName, bool useLegacyEncoding, int maxPacketSize = Native.NdisApi.MAX_ETHER_FRAME)
    {
        Encoding encoding = useLegacyEncoding ? Encoding.GetEncoding("ISO-8859-1") : null;
        return Open(driverName, encoding, maxPacketSize);
    }

    /// <summary>
    /// Opens the filter driver.
    /// </summary>
    /// <param name="driverName">The name of the driver.</param>
    /// <param name="driverNameEncoding">The driver name encoding.</param>
    /// <param name="maxPacketSize">The maximum packet size in bytes, defaults to <see cref="Native.NdisApi.MAX_ETHER_FRAME" />.</param>
    /// <returns><see cref="NdisApi" />.</returns>
    public static NdisApi Open(string driverName = "NDISRD", Encoding driverNameEncoding = null, int maxPacketSize = Native.NdisApi.MAX_ETHER_FRAME)
	{
		if (!NdisApiDllExists())
			throw new DllNotFoundException("Missing NDIS DLL.");

		// Encode the terminator with the name so both Unicode and legacy DLLs receive a native string.
		if (driverName != null && !driverName.EndsWith("\0", StringComparison.Ordinal))
			driverName += '\0';

		byte[] driverNameBytes = (driverNameEncoding ?? Encoding.Unicode).GetBytes(driverName);
		SafeFilterDriverHandle handle = Native.NdisApi.OpenFilterDriver(driverNameBytes);
		if (handle.IsInvalid)
			throw new Win32Exception(Marshal.GetLastWin32Error());

		return new NdisApi(handle, driverNameBytes, maxPacketSize);
	}

	/// <summary>
	/// Closes the filter driver.
	/// </summary>
	/// <remarks>
	/// Fast i/o sections belong to the closed handle and are no longer updated by the driver. The memory of these sections stays valid until
	/// this instance is disposed. Call <see cref="Reopen" /> before initializing fast i/o again.
	/// The driver only drops events and resets adapter modes and packet filters once its last handle is closed, including the ones of other processes.
	/// Reset what you have set before closing.
	/// </remarks>
	public void Close()
	{
		lock (_lifecycleLock)
		{
			DetachFastIOSections();
			Handle.Close();
		}
	}

	/// <summary>
	/// Reopens the filter driver.
	/// </summary>
	/// <remarks>
	/// Fast i/o sections belong to the closed handle and are no longer updated by the driver, call <see cref="InitializeFastIo(int, out Native.NdisApi.FAST_IO_SECTION*, out Native.NdisApi.FAST_IO_SECTION*)" /> again
	/// to get new ones. The memory of the previous sections stays valid until this instance is disposed, so it adds up if this is repeated.
	/// Methods that are still running on another thread don't continue on the new handle. If these need another native call, they throw an <see cref="ObjectDisposedException" />.
	/// </remarks>
	/// <exception cref="ObjectDisposedException">This instance is disposed.</exception>
	public void Reopen()
	{
		lock (_lifecycleLock)
		{
			if (_isDisposed)
				throw new ObjectDisposedException(nameof(NdisApi));

			if (_driverNameBytes == null || _driverNameBytes.Length == 0)
				throw new Exception("Missing driver name.");

			Close();

			SetHandle(Native.NdisApi.OpenFilterDriver(_driverNameBytes));
		}
	}

	/// <summary>
	/// Gets the native version of the filter driver.
	/// </summary>
	/// <returns>The version in the format of <see cref="Native.NdisApi.NDISRD_VERSION" />, or <c>0xFFFFFFFF</c> if the driver is not loaded.</returns>
	/// <remarks>Check <see cref="IsDriverLoaded" /> before comparing versions.</remarks>
	public uint GetNativeVersion()
	{
		return Native.NdisApi.GetDriverVersion(Handle.ThrowIfClosing());
	}

	/// <summary>
	/// Gets the version of the filter driver.
	/// </summary>
	/// <param name="fileName">Name of the driver file in the system drivers directory, without path and extension.</param>
	/// <returns>The <see cref="Version" />, or <c>0.0.0.0</c> if the driver is not installed.</returns>
	public Version GetVersion(string fileName = "ndisrd")
	{
		string filePath = GetDriverPath(fileName);
        if (File.Exists(filePath))
        {
            // The version string can contain more than the version, such as the build branch for drivers of Windows.
            var fileVersionInfo = FileVersionInfo.GetVersionInfo(filePath);
            return new Version(fileVersionInfo.FileMajorPart, fileVersionInfo.FileMinorPart, fileVersionInfo.FileBuildPart, fileVersionInfo.FilePrivatePart);
        }

        return new Version(0, 0, 0, 0);
    }

	/// <summary>
	/// Determines whether the driver has been loaded.
	/// </summary>
	/// <returns><c>true</c> if the driver is loaded; otherwise, <c>false</c>.</returns>
	public bool IsDriverLoaded()
	{
		return Native.NdisApi.IsDriverLoaded(Handle.ThrowIfClosing());
	}

	/// <summary>
	/// Determines whether the driver is installed.
	/// </summary>
	/// <param name="fileName">Name of the driver file in the system drivers directory, without path and extension.</param>
	/// <returns><c>true</c> if the driver is installed; otherwise, <c>false</c>.</returns>
	public bool IsDriverInstalled(string fileName = "ndisrd")
	{
		string filePath = GetDriverPath(fileName);
		return File.Exists(filePath);
	}

	/// <summary>
	/// Gets the path of the driver file.
	/// </summary>
	/// <param name="fileName">Name of the file.</param>
	/// <returns>The path, or <c>null</c> if <paramref name="fileName" /> isn't a bare file name.</returns>
	private static string GetDriverPath(string fileName)
	{
		// Path.Combine drops the drivers directory if the last part is an absolute path. The invalid characters include the directory and volume separators.
		if (fileName != null && fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
			return null;

		return Path.Combine(OperatingSystem.GetNativeSystemDirectory(), "drivers", fileName + ".sys");
	}

	/// <summary>
	/// Uninstalls the driver.
	/// </summary>
	/// <returns><c>true</c> if uninstalled, <c>false</c> otherwise.</returns>
	public bool UninstallDriver()
	{
		return UninstallDriver("nt_ndisrd");
	}

	/// <summary>
	/// Uninstalls the driver.
	/// </summary>
	/// <param name="componentId">The component identifier.</param>
	/// <returns><c>true</c> if uninstalled, <c>false</c> otherwise.</returns>
	public bool UninstallDriver(string componentId)
	{
		return NetCfg.Uninstall(componentId);
	}

	/// <summary>
	/// Installs the driver.
	/// </summary>
	/// <param name="rootPath">The path containing the driver files, this should contain the original folder structure.</param>
	/// <returns><c>true</c> if installed, <c>false</c> otherwise.</returns>
	public bool InstallDriver(string rootPath)
	{
		return InstallDriver(rootPath, "ndisrd_lwf.inf", "nt_ndisrd");
	}

	/// <summary>
	/// Installs the driver.
	/// </summary>
	/// <param name="rootPath">The path containing the driver files, this should contain the original folder structure.</param>
	/// <param name="infFileName">Name of the inf file.</param>
	/// <param name="componentId">The component identifier.</param>
	/// <returns><c>true</c> if installed, <c>false</c> otherwise.</returns>
	public bool InstallDriver(string rootPath, string infFileName, string componentId)
	{
		string osName;

        if (OperatingSystem.IsWindows10OrGreater())
            osName = "win10";
		else if (OperatingSystem.IsWindows8())
			osName = "win8";
		else if (OperatingSystem.IsWindows7())
            osName = "win7";
        else
            return false;

		string[] architectures;

		if (OperatingSystem.IsWindows10RS3OrGreater() && IsArm64())
			architectures = new[] { "arm64" };
		else if (Environment.Is64BitOperatingSystem)
			architectures = new[] { "amd64", "x64" };
		else
			architectures = new[] { "i386", "x86" };

		string foundPath = null;

		foreach (string architecture in architectures)
		{
			// .\win10\amd64\.
			string path = Path.Combine(rootPath, osName, architecture);
			if (Directory.Exists(path))
			{
				foundPath = path;
				break;
			}

			// .\amd64\win10\.
			path = Path.Combine(rootPath, architecture, osName);
			if (Directory.Exists(path))
			{
				foundPath = path;
				break;
			}
		}

		// netcfg.exe runs in another working directory, so it can't find the file with a relative path.
		return foundPath != null && NetCfg.Install(Path.GetFullPath(Path.Combine(foundPath, infFileName)), componentId);

		static bool IsArm64()
		{
			IntPtr handle = Process.GetCurrentProcess().Handle;
			Kernel32.IsWow64Process2(handle, out _, out ushort nativeMachine);
			return nativeMachine == 0xaa64;
		}
	}

	/// <summary>
	/// Installs the certificate for the driver.
	/// </summary>
	/// <param name="path">The path.</param>
	/// <returns><c>true</c> if installed, <c>false</c> otherwise.</returns>
	public bool InstallCertificate(string path)
	{
		try
		{
			var x509Store = new X509Store(StoreName.TrustedPublisher, StoreLocation.LocalMachine);
			var x509Certificate = new X509Certificate2(path);

			x509Store.Open(OpenFlags.ReadWrite);
			x509Store.Add(x509Certificate);
			x509Store.Close();

			return true;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>
	/// Gets the bytes returned.
	/// </summary>
	/// <returns><see cref="uint" />.</returns>
	public uint GetBytesReturned()
	{
		return Native.NdisApi.GetBytesReturned(Handle.ThrowIfClosing());
	}

	/// <summary>
	/// Gets the MTU decrement.
	/// </summary>
	/// <returns><see cref="uint" />.</returns>
	public uint GetMtuDecrement()
	{
		return Native.NdisApi.GetMTUDecrement();
	}

	/// <summary>
	/// Sets the MTU decrement.
	/// </summary>
	/// <param name="mtuDecrement">The MTU decrement.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool SetMtuDecrement(uint mtuDecrement)
	{
		return Native.NdisApi.SetMTUDecrement(mtuDecrement);
	}

	/// <summary>
	/// Gets the adapters startup mode.
	/// </summary>
	/// <returns><see cref="Native.NdisApi.MSTCP_FLAGS" />.</returns>
	public Native.NdisApi.MSTCP_FLAGS GetAdaptersStartupMode()
	{
		return Native.NdisApi.GetAdaptersStartupMode();
	}

	/// <summary>
	/// Gets the network adapters.
	/// </summary>
	/// <returns>The <see cref="NetworkAdapter" />s.</returns>
	public IEnumerable<NetworkAdapter> GetNetworkAdapters()
	{
		return GetNetworkAdapters(Handle);
	}

	/// <summary>
	/// Gets the network adapters.
	/// </summary>
	/// <param name="handle">The handle.</param>
	/// <returns>The <see cref="NetworkAdapter" />s.</returns>
	private IEnumerable<NetworkAdapter> GetNetworkAdapters(SafeFilterDriverHandle handle)
	{
		var adapterList = new Native.NdisApi.TCP_AdapterList();
		if (!Native.NdisApi.GetTcpipBoundAdaptersInfo(handle.ThrowIfClosing(), ref adapterList))
			return Array.Empty<NetworkAdapter>();

		var result = new List<NetworkAdapter>((int)adapterList.m_nAdapterCount);

		for (int i = 0; i < adapterList.m_nAdapterCount; i++)
		{
			result.Add(new NetworkAdapter(adapterList.m_nAdapterHandle[i],
										  adapterList.m_szAdapterNameList.Skip(i * Native.NdisApi.ADAPTER_NAME_SIZE).Take(Native.NdisApi.ADAPTER_NAME_SIZE).ToArray(),
										  adapterList.m_nAdapterMediumList[i],
										  adapterList.m_czCurrentAddress.Skip(i * Native.NdisApi.ETHER_ADDR_LENGTH).Take(Native.NdisApi.ETHER_ADDR_LENGTH).ToArray(),
										  adapterList.m_usMTU[i],
										  this));
		}

		return result;
	}

	/// <summary>
	/// Gets the network adapters with all specified <see cref="flags" />.
	/// </summary>
	/// <param name="flags">The flags.</param>
	/// <returns><see cref="NetworkAdapter" />s.</returns>
	/// <exception cref="ObjectDisposedException">The filter driver is closed or reopened while enumerating.</exception>
	public IEnumerable<NetworkAdapter> GetNetworkAdapters(Native.NdisApi.MSTCP_FLAGS flags)
	{
		SafeFilterDriverHandle handle = Handle;

		foreach (NetworkAdapter networkAdapter in GetNetworkAdapters(handle))
		{
			if (GetAdapterMode(handle, networkAdapter, out Native.NdisApi.ADAPTER_MODE adapterMode) && adapterMode.dwFlags.Equals(flags))
				yield return networkAdapter;
		}
	}

	/// <summary>
	/// Sets the adapter mode to the specified <see cref="flags" />.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <param name="flags">The flags.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool SetAdapterMode(NetworkAdapter networkAdapter, Native.NdisApi.MSTCP_FLAGS flags)
	{
		var adapterMode = new Native.NdisApi.ADAPTER_MODE { dwFlags = flags, hAdapterHandle = networkAdapter.Handle };
		return Native.NdisApi.SetAdapterMode(Handle.ThrowIfClosing(), ref adapterMode);
	}

	/// <summary>
	/// Resets the adapter mode by clearing all set flags.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool ResetAdapterMode(NetworkAdapter networkAdapter)
	{
		var adapterMode = new Native.NdisApi.ADAPTER_MODE { dwFlags = Native.NdisApi.MSTCP_FLAGS.MSTCP_FLAG_NONE, hAdapterHandle = networkAdapter.Handle };
		return Native.NdisApi.SetAdapterMode(Handle.ThrowIfClosing(), ref adapterMode);
	}

	/// <summary>
	/// Sets the packet event to the specified <see cref="networkAdapter" />.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <param name="waitHandle">The wait handle.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="ObjectDisposedException">This instance is disposed or the filter driver is closed.</exception>
	public bool SetPacketEvent(NetworkAdapter networkAdapter, WaitHandle waitHandle)
	{
		return SetPacketEvent(networkAdapter, waitHandle?.SafeWaitHandle);
	}

	/// <summary>
	/// Sets the packet event to the specified <see cref="networkAdapter" />.
	/// </summary>
	/// <remarks>This will not set the <see cref="networkAdapter" />'s wait handle.</remarks>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <param name="safeWaitHandle">The safe wait handle.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="ObjectDisposedException">This instance is disposed or the filter driver is closed.</exception>
	public bool SetPacketEvent(NetworkAdapter networkAdapter, SafeWaitHandle safeWaitHandle)
	{
		lock (_lifecycleLock)
		{
			ThrowIfClosed();
			return Native.NdisApi.SetPacketEvent(Handle, networkAdapter.Handle, safeWaitHandle);
		}
	}

	/// <summary>
	/// Sets the packet event to the specified <see cref="networkAdapter" />.
	/// </summary>
	/// <remarks>This will not set the <see cref="networkAdapter" />'s wait handle.</remarks>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <param name="handle">The handle.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="ObjectDisposedException">This instance is disposed or the filter driver is closed.</exception>
	public bool SetPacketEvent(NetworkAdapter networkAdapter, IntPtr handle)
	{
		lock (_lifecycleLock)
		{
			ThrowIfClosed();
			return Native.NdisApi.SetPacketEvent(Handle, networkAdapter.Handle, handle);
		}
	}

	/// <summary>
	/// Resets the currently set packet event.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool ResetPacketEvent(NetworkAdapter networkAdapter)
	{
		return Native.NdisApi.SetPacketEvent(Handle, networkAdapter.Handle, IntPtr.Zero);
	}

	/// <summary>
	/// Sets the WAN event.
	/// </summary>
	/// <param name="safeWaitHandle">The safe wait handle.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="ObjectDisposedException">This instance is disposed or the filter driver is closed.</exception>
	public bool SetWanEvent(SafeWaitHandle safeWaitHandle)
	{
		lock (_lifecycleLock)
		{
			ThrowIfClosed();
			return Native.NdisApi.SetWANEvent(Handle, safeWaitHandle);
		}
	}

	/// <summary>
	/// Sets the adapter list change event.
	/// </summary>
	/// <param name="safeWaitHandle">The safe wait handle.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="ObjectDisposedException">This instance is disposed or the filter driver is closed.</exception>
	public bool SetAdapterListChangeEvent(SafeWaitHandle safeWaitHandle)
	{
		lock (_lifecycleLock)
		{
			ThrowIfClosed();
			return Native.NdisApi.SetAdapterListChangeEvent(Handle, safeWaitHandle);
		}
	}

	/// <summary>
	/// Reads the packet to the specified <see cref="ethRequest" />.
	/// </summary>
	/// <param name="ethRequest">The ether request.</param>
	/// <remarks>The adapter handle needs to be set.</remarks>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool ReadPacket(ref Native.NdisApi.ETH_REQUEST ethRequest)
	{
		return Native.NdisApi.ReadPacket(Handle.ThrowIfClosing(), ref ethRequest);
	}

	/// <summary>
	/// Reads the packets to the specified <see cref="buffers" />.
	/// </summary>
	/// <param name="buffers">The buffers.</param>
	/// <param name="dwPacketsNum">The number of packets that can be read in the <see cref="buffers" />.</param>
	/// <param name="pdwPacketsSuccess">The number of read packets.</param>
	/// <remarks>This isn't supported in 32-bit processes on 64-bit Windows and returns <c>false</c> there.</remarks>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool ReadPacketsUnsorted(IntPtr[] buffers, uint dwPacketsNum, ref uint pdwPacketsSuccess)
	{
		return Native.NdisApi.ReadPacketsUnsorted(Handle.ThrowIfClosing(), buffers, dwPacketsNum, ref pdwPacketsSuccess);
	}

	/// <summary>
	/// Reads the packets to the specified <see cref="ethMRequest" />.
	/// </summary>
	/// <param name="ethMRequest">The ether multiple request.</param>
	/// <remarks>The adapter handle needs to be set.</remarks>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool ReadPackets(Native.NdisApi.ETH_M_REQUEST* ethMRequest)
	{
		return Native.NdisApi.ReadPackets(Handle.ThrowIfClosing(), ethMRequest);
	}

	/// <summary>
	/// Sends the packet to adapter.
	/// </summary>
	/// <param name="ethRequest">The ether request.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool SendPacketToAdapter(ref Native.NdisApi.ETH_REQUEST ethRequest)
	{
		return Native.NdisApi.SendPacketToAdapter(Handle.ThrowIfClosing(), ref ethRequest);
	}

	/// <summary>
	/// Sends the packet to MSTCP.
	/// </summary>
	/// <param name="ethRequest">The ether request.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool SendPacketToMstcp(ref Native.NdisApi.ETH_REQUEST ethRequest)
	{
		return Native.NdisApi.SendPacketToMstcp(Handle.ThrowIfClosing(), ref ethRequest);
	}

	/// <summary>
	/// Sends the packet to MSTCP or adapter.
	/// </summary>
	/// <param name="ethRequest">The ether request.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool SendPacket(ref Native.NdisApi.ETH_REQUEST ethRequest)
	{
		using MemoryUser memoryUser = UseMemory();

		var buffer = (Native.NdisApi.INTERMEDIATE_BUFFER*)ethRequest.EthPacket.Buffer;
		return buffer->m_dwDeviceFlags == Native.NdisApi.PACKET_FLAG.PACKET_FLAG_ON_SEND ? SendPacketToAdapter(ref ethRequest) : SendPacketToMstcp(ref ethRequest);
	}

	/// <summary>
	/// Sends the packets to the adapter.
	/// </summary>
	/// <param name="ethMRequest">The ether multiple request.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool SendPacketsToAdapter(Native.NdisApi.ETH_M_REQUEST* ethMRequest)
	{
		return Native.NdisApi.SendPacketsToAdapter(Handle.ThrowIfClosing(), ethMRequest);
	}

	/// <summary>
	/// Sends the packets to adapters.
	/// </summary>
	/// <param name="buffers">The buffers.</param>
	/// <param name="dwPacketsNum">The number of packets that should be send from the <see cref="buffers" />.</param>
	/// <param name="pdwPacketsSuccess">The number of send packets.</param>
	/// <remarks>
	/// Success doesn't mean that all packets were accepted: the number of sent packets can be lower than <see cref="dwPacketsNum" /> and
	/// doesn't tell which packets were accepted, so do not use it as an offset to retry from.
	/// This isn't supported in 32-bit processes on 64-bit Windows and returns <c>false</c> there.
	/// </remarks>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool SendPacketsToAdaptersUnsorted(IntPtr[] buffers, uint dwPacketsNum, ref uint pdwPacketsSuccess)
	{
		return Native.NdisApi.SendPacketsToAdaptersUnsorted(Handle.ThrowIfClosing(), buffers, dwPacketsNum, ref pdwPacketsSuccess);
	}

	/// <summary>
	/// Sends the packets to MSTCP.
	/// </summary>
	/// <param name="ethMRequest">The ether multiple request.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool SendPacketsToMstcp(Native.NdisApi.ETH_M_REQUEST* ethMRequest)
	{
		return Native.NdisApi.SendPacketsToMstcp(Handle.ThrowIfClosing(), ethMRequest);
	}

	/// <summary>
	/// Sends the packets to MSTCP.
	/// </summary>
	/// <param name="buffers">The buffers.</param>
	/// <param name="dwPacketsNum">The number of packets that should be send from the <see cref="buffers" />.</param>
	/// <param name="pdwPacketsSuccess">The number of sent packets.</param>
	/// <remarks>
	/// Success doesn't mean that all packets were accepted: the number of sent packets can be lower than <see cref="dwPacketsNum" /> and
	/// doesn't tell which packets were accepted, so do not use it as an offset to retry from.
	/// This isn't supported in 32-bit processes on 64-bit Windows and returns <c>false</c> there.
	/// </remarks>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool SendPacketsToMstcpUnsorted(IntPtr[] buffers, uint dwPacketsNum, ref uint pdwPacketsSuccess)
	{
		return Native.NdisApi.SendPacketsToMstcpUnsorted(Handle.ThrowIfClosing(), buffers, dwPacketsNum, ref pdwPacketsSuccess);
	}

	/// <summary>
	/// Sends the packets.
	/// </summary>
	/// <param name="buffers">The buffers.</param>
	/// <param name="dwPacketsNum">The number of packets that should be send from the <see cref="buffers" />.</param>
	/// <param name="pdwPacketsSuccess">The number of sent packets.</param>
	/// <remarks>
	/// Success doesn't mean that all packets were accepted: the number of sent packets can be lower than <see cref="dwPacketsNum" /> and
	/// doesn't tell which packets were accepted, so do not use it as an offset to retry from.
	/// This isn't supported in 32-bit processes on 64-bit Windows and returns <c>false</c> there.
	/// </remarks>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="ObjectDisposedException">
	/// This instance is disposed or the filter driver is closed. If that happens or the driver is reopened while sending, some packets can already be sent.
	/// </exception>
	public bool SendPacketsUnsorted(IntPtr[] buffers, uint dwPacketsNum, out uint pdwPacketsSuccess)
	{
		using MemoryUser memoryUser = UseMemory();
		SafeFilterDriverHandle handle = Handle;

		ArrayPool<IntPtr> arrayPool = _arrayPool;

		IntPtr[] mstcpBuffers = arrayPool.Rent((int)dwPacketsNum);
		IntPtr[] adapterBuffers = arrayPool.Rent((int)dwPacketsNum);

		uint mstcpBufferCount = 0u;
		uint adapterBufferCount = 0u;

		for (int i = 0; i < dwPacketsNum; i++)
		{
			var buffer = (Native.NdisApi.INTERMEDIATE_BUFFER*)buffers[i];

			if (buffer->m_dwDeviceFlags == Native.NdisApi.PACKET_FLAG.PACKET_FLAG_ON_SEND)
				adapterBuffers[adapterBufferCount++] = buffers[i];
			else
				mstcpBuffers[mstcpBufferCount++] = buffers[i];
		}

		bool success = true;
		int error = 0;
		uint packetsSuccess = 0u;

		if (adapterBufferCount > 0)
			KeepFirstError(Native.NdisApi.SendPacketsToAdaptersUnsorted(handle.ThrowIfClosing(), adapterBuffers, adapterBufferCount, ref packetsSuccess), ref success, ref error);

		if (mstcpBufferCount > 0)
		{
			uint mstcpPacketsSuccess = 0u;
			KeepFirstError(Native.NdisApi.SendPacketsToMstcpUnsorted(handle.ThrowIfClosing(), mstcpBuffers, mstcpBufferCount, ref mstcpPacketsSuccess), ref success, ref error);
			packetsSuccess += mstcpPacketsSuccess;
		}

		pdwPacketsSuccess = packetsSuccess;

		arrayPool.Return(mstcpBuffers);
		arrayPool.Return(adapterBuffers);

		if (!success)
			Kernel32.SetLastError(error);

		return success;
	}

	/// <summary>
	/// Adds the result of a native call, as a later successful call would otherwise clear the error of a failed one.
	/// </summary>
	/// <param name="result">The result of the native call.</param>
	/// <param name="success">Set to <c>false</c> if the call failed.</param>
	/// <param name="error">Set to the error of the call if it's the first that failed.</param>
	private static void KeepFirstError(bool result, ref bool success, ref int error)
	{
		if (result)
			return;

		if (success)
			error = Marshal.GetLastWin32Error();

		success = false;
	}

	/// <summary>
	/// Sends the packets to MSTCP or adapter.
	/// </summary>
	/// <param name="ethMRequest">The ether multiple request.</param>
	/// <param name="packets">The optional packets.</param>
	/// <remarks>Packets are sent in batches. The remaining batches are still sent after a failure, and the last error is the one of the first failure.</remarks>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="ObjectDisposedException">
	/// This instance is disposed or the filter driver is closed. If that happens or the driver is reopened while sending, some packets can already be sent.
	/// </exception>
	public bool SendPackets(Native.NdisApi.ETH_M_REQUEST* ethMRequest, Native.NdisApi.NDISRD_ETH_Packet[] packets = null)
	{
		using MemoryUser memoryUser = UseMemory();
		SafeFilterDriverHandle handle = Handle;

		Span<Native.NdisApi.NDISRD_ETH_Packet> packetsToSend = packets == null
			? ethMRequest->EthPackets.Slice(0, (int)ethMRequest->dwPacketsSuccess)
			: packets.AsSpan();

		lock (_lock)
		{
			bool success = true;
			int error = 0;

			for (int i = 0; i < packetsToSend.Length; i += EthMRequestPacketSize)
			{
				int count = Math.Min(EthMRequestPacketSize, packetsToSend.Length - i);
				KeepFirstError(SendPackets(handle, ethMRequest->hAdapterHandle, packetsToSend.Slice(i, count)), ref success, ref error);
			}

			if (!success)
				Kernel32.SetLastError(error);

			return success;
		}
	}

	/// <summary>
	/// Sends up to <see cref="EthMRequestPacketSize" /> packets to MSTCP or adapter.
	/// </summary>
	/// <param name="handle">The handle.</param>
	/// <param name="adapterHandle">The adapter handle.</param>
	/// <param name="packets">The packets.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	private bool SendPackets(SafeFilterDriverHandle handle, IntPtr adapterHandle, Span<Native.NdisApi.NDISRD_ETH_Packet> packets)
	{
		_ethPacketsToAdapter->hAdapterHandle = adapterHandle;
		_ethPacketsToMstcp->hAdapterHandle = adapterHandle;
		_ethPacketsToAdapter->dwPacketsNumber = EthMRequestPacketSize;
		_ethPacketsToMstcp->dwPacketsNumber = EthMRequestPacketSize;

		Span<Native.NdisApi.NDISRD_ETH_Packet> adapterPackets = _ethPacketsToAdapter->EthPackets;
		Span<Native.NdisApi.NDISRD_ETH_Packet> mstcpPackets = _ethPacketsToMstcp->EthPackets;

		uint adapterPacketCount = 0u;
		uint mstcpPacketCount = 0u;

		for (int i = 0; i < packets.Length; i++)
		{
			IntPtr buffer = packets[i].Buffer;

			if (((Native.NdisApi.INTERMEDIATE_BUFFER*)buffer)->m_dwDeviceFlags == Native.NdisApi.PACKET_FLAG.PACKET_FLAG_ON_SEND)
				adapterPackets[(int)adapterPacketCount++].Buffer = buffer;
			else
				mstcpPackets[(int)mstcpPacketCount++].Buffer = buffer;
		}

		_ethPacketsToAdapter->dwPacketsNumber = _ethPacketsToAdapter->dwPacketsSuccess = adapterPacketCount;
		_ethPacketsToMstcp->dwPacketsNumber = _ethPacketsToMstcp->dwPacketsSuccess = mstcpPacketCount;

		bool success = true;
		int error = 0;

		if (mstcpPacketCount > 0)
			KeepFirstError(Native.NdisApi.SendPacketsToMstcp(handle.ThrowIfClosing(), _ethPacketsToMstcp), ref success, ref error);

		if (adapterPacketCount > 0)
			KeepFirstError(Native.NdisApi.SendPacketsToAdapter(handle.ThrowIfClosing(), _ethPacketsToAdapter), ref success, ref error);

		if (!success)
			Kernel32.SetLastError(error);

		return success;
	}

	/// <summary>
	/// Flushes the adapter packet queue.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool FlushAdapterPacketQueue(NetworkAdapter networkAdapter)
	{
		return Native.NdisApi.FlushAdapterPacketQueue(Handle.ThrowIfClosing(), networkAdapter.Handle);
	}

	/// <summary>
	/// Gets the size of the adapter packet queue.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <returns>The queue size if valid, <c>-1</c> otherwise.</returns>
	public int GetAdapterPacketQueueSize(NetworkAdapter networkAdapter)
	{
		uint size = 0;
		if (Native.NdisApi.GetAdapterPacketQueueSize(Handle.ThrowIfClosing(), networkAdapter.Handle, ref size))
			return (int)size;

		return -1;
	}

	/// <summary>
	/// Performs a query or set operation on the adapter provided by <see cref="packetOidData" />,
	/// </summary>
	/// <param name="packetOidData">The packet oid data.</param>
	/// <param name="set">If set to <c>true</c>, sets the packet oid data.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="ArgumentException">The length is larger than the structure, use <see cref="CreatePacketOidData" /> instead.</exception>
	/// <exception cref="ObjectDisposedException">This instance is disposed or the filter driver is closed.</exception>
	public bool NdisrdRequest(ref Native.NdisApi.PACKET_OID_DATA packetOidData, bool set)
	{
		// The length is checked before the native call.
		using MemoryUser memoryUser = UseMemory();

		return Native.NdisApi.NdisrdRequest(Handle.ThrowIfClosing(), ref packetOidData, set);
	}

	/// <summary>
	/// Performs a query or set operation on the adapter provided by <see cref="packetOidData" />,
	/// </summary>
	/// <param name="packetOidData">The packet oid data.</param>
	/// <param name="set">If set to <c>true</c>, sets the data of <paramref name="packetOidData" />.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool NdisrdRequest(Native.NdisApi.PACKET_OID_DATA* packetOidData, bool set)
	{
		return Native.NdisApi.NdisrdRequest(Handle.ThrowIfClosing(), packetOidData, set);
	}

	/// <summary>
	/// Initializes the fast i/o.
	/// </summary>
	/// <param name="fastIOSection">The fast i/o section, which must be zeroed.</param>
	/// <param name="size">The size.</param>
	/// <remarks>
	/// The driver writes to the section until the native handle is closed, which can be later than <see cref="Close" /> if another thread still uses it.
	/// Keep the memory allocated until then. For a section from <see cref="CreateFastIOSection" />, don't call <see cref="DisposeObject(IntPtr)" />:
	/// its memory is freed at the right time after <see cref="Dispose" />.
	/// This isn't supported in 32-bit processes on 64-bit Windows and returns <c>false</c> there.
	/// </remarks>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="ObjectDisposedException">This instance is disposed or the filter driver is closed.</exception>
	public bool InitializeFastIo(Native.NdisApi.FAST_IO_SECTION* fastIOSection, uint size)
	{
		lock (_lifecycleLock)
		{
			ThrowIfClosed();
			return Native.NdisApi.InitializeFastIo(Handle, fastIOSection, size);
		}
	}

	/// <summary>
	/// Adds the secondary fast i/o.
	/// </summary>
	/// <param name="fastIOSection">The fast i/o section, which must be zeroed.</param>
	/// <param name="size">The size.</param>
	/// <remarks>
	/// The driver writes to the section until the native handle is closed, which can be later than <see cref="Close" /> if another thread still uses it.
	/// Keep the memory allocated until then. For a section from <see cref="CreateFastIOSection" />, don't call <see cref="DisposeObject(IntPtr)" />:
	/// its memory is freed at the right time after <see cref="Dispose" />.
	/// This isn't supported in 32-bit processes on 64-bit Windows and returns <c>false</c> there.
	/// </remarks>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="ObjectDisposedException">This instance is disposed or the filter driver is closed.</exception>
	public bool AddSecondaryFastIo(Native.NdisApi.FAST_IO_SECTION* fastIOSection, uint size)
	{
		lock (_lifecycleLock)
		{
			ThrowIfClosed();
			return Native.NdisApi.AddSecondaryFastIo(Handle, fastIOSection, size);
		}
	}

	/// <summary>
	/// Initializes the fast i/o. If successful, this will set <see cref="_fastIOSection" /> to the underlying <see cref="Native.NdisApi.FAST_IO_SECTION" />.
	/// </summary>
	/// <param name="numberOfPackets">The number of packets.</param>
	/// <param name="fastIOSection">The resulting fast i/o section.</param>
	/// <param name="secondaryFastIOSection">The resulting secondary fast i/o section.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="ArgumentException">Cannot reinitialize fast i/o, you need to create a new instance.</exception>
	/// <exception cref="ObjectDisposedException">This instance is disposed or the filter driver is closed.</exception>
	/// <remarks>
	/// If this fails, some sections can still be registered with the driver, which only releases these when the handle is closed.
	/// Call <see cref="Reopen" /> before trying again. This isn't supported in 32-bit processes on 64-bit Windows and always fails there.
	/// </remarks>
	public bool InitializeFastIo(int numberOfPackets, out Native.NdisApi.FAST_IO_SECTION* fastIOSection, out Native.NdisApi.FAST_IO_SECTION* secondaryFastIOSection)
	{
		bool initialized = InitializeFastIo(numberOfPackets, 1, out fastIOSection, out Native.NdisApi.FAST_IO_SECTION*[] secondaryFastIOSections);
		secondaryFastIOSection = initialized ? secondaryFastIOSections[0] : null;
		return initialized;
	}

	/// <summary>
	/// Initializes the fast i/o. If successful, this will set <see cref="_fastIOSection" /> to the underlying <see cref="Native.NdisApi.FAST_IO_SECTION" />.
	/// </summary>
	/// <param name="numberOfPackets">The number of packets.</param>
	/// <param name="numberOfSecondaryFastIOSections">The number of secondary fast i/o sections.</param>
	/// <param name="fastIOSection">The resulting fast i/o section.</param>
	/// <param name="secondaryFastIOSections">The secondary fast i/o sections.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="ArgumentException">Cannot reinitialize fast i/o, you need to create a new instance.</exception>
	/// <exception cref="ObjectDisposedException">This instance is disposed or the filter driver is closed.</exception>
	/// <remarks>
	/// If this fails, some sections can still be registered with the driver, which only releases these when the handle is closed.
	/// Call <see cref="Reopen" /> before trying again. This isn't supported in 32-bit processes on 64-bit Windows and always fails there.
	/// </remarks>
	public bool InitializeFastIo
	(
		int numberOfPackets,
		int numberOfSecondaryFastIOSections,
		out Native.NdisApi.FAST_IO_SECTION* fastIOSection,
		out Native.NdisApi.FAST_IO_SECTION*[] secondaryFastIOSections)
	{
		if (numberOfSecondaryFastIOSections is < 1 or > 15)
			throw new ArgumentException("The number of secondary fast i/o sections must be between 1 and 15.");

		lock (_lifecycleLock)
		{
			// Also checked before returning the current sections, as closing the handle directly doesn't detach these.
			ThrowIfClosed();

			if (_fastIOSection != null)
			{
				if (_fastIOSectionNumberOfPackets != numberOfPackets || _secondaryFastIOSections.Length != numberOfSecondaryFastIOSections)
					throw new ArgumentException("Cannot reinitialize fast i/o, you need to create a new instance.");

				fastIOSection = _fastIOSection;
				secondaryFastIOSections = _secondaryFastIOSections;
				return true;
			}

			fastIOSection = null;
			secondaryFastIOSections = null;

			Native.NdisApi.FAST_IO_SECTION* registeredSection = RegisterFastIOSection(numberOfPackets, false);
			if (registeredSection == null)
				return false;

			var registeredSecondarySections = new Native.NdisApi.FAST_IO_SECTION*[numberOfSecondaryFastIOSections];

			for (int i = 0; i < numberOfSecondaryFastIOSections; i++)
			{
				registeredSecondarySections[i] = RegisterFastIOSection(numberOfPackets, true);
				if (registeredSecondarySections[i] == null)
					return false;
			}

			_fastIOSection = fastIOSection = registeredSection;
			_secondaryFastIOSections = secondaryFastIOSections = registeredSecondarySections;
			_fastIOSectionNumberOfPackets = numberOfPackets;
			return true;
		}
	}

	/// <summary>
	/// Allocates a fast i/o section and registers it with the driver.
	/// </summary>
	/// <param name="numberOfPackets">The number of packets.</param>
	/// <param name="isSecondary">If set to <c>true</c>, registers a secondary section.</param>
	/// <returns>The section, or <c>null</c> if the driver didn't accept it.</returns>
	/// <remarks>
	/// The driver can't unregister sections and keeps writing to these until the handle is closed, so a registered section is only freed by
	/// <see cref="ReleaseMemory" />, also if initializing fails later on.
	/// </remarks>
	private Native.NdisApi.FAST_IO_SECTION* RegisterFastIOSection(int numberOfPackets, bool isSecondary)
	{
		uint size = (uint)(Native.NdisApi.FAST_IO_SECTION.SizeOfHeader + (IntermediateBufferSize * numberOfPackets));

		IntPtr pointer = Marshal.AllocHGlobal((int)size);
		_fastIOSectionMemory.Add(pointer);
		Kernel32.RtlZeroMemory(pointer, (int)size); // This must be set to zero.

		var section = (Native.NdisApi.FAST_IO_SECTION*)pointer;
		if (isSecondary ? AddSecondaryFastIo(section, size) : InitializeFastIo(section, size))
			return section;

		_fastIOSectionMemory.Remove(pointer);
		Marshal.FreeHGlobal(pointer);
		return null;
	}

	/// <summary>
	/// Throws if fast i/o sections and events can't be registered anymore. Call this with <see cref="_lifecycleLock" /> held.
	/// </summary>
	/// <remarks>
	/// If another thread still uses a closed handle, the driver still accepts these. It drops fast i/o sections once that thread is done, but events only once no other handle to the driver is open.
	/// </remarks>
	private void ThrowIfClosed()
	{
		if (_isDisposed)
			throw new ObjectDisposedException(nameof(NdisApi));

		if (Handle.IsClosing)
			throw new ObjectDisposedException(nameof(Handle), "The filter driver is closed, reopen it first.");
	}

	/// <summary>
	/// Detaches the current fast i/o sections, their memory is freed by <see cref="ReleaseMemory" />.
	/// </summary>
	private void DetachFastIOSections()
	{
		_fastIOSection = null;
		_fastIOSectionNumberOfPackets = 0;
		_secondaryFastIOSections = null;
	}

	/// <summary>
	/// Sets the hardware packet filter.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <param name="ndisPacketType">Type of the ndis packet.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool SetHwPacketFilter(NetworkAdapter networkAdapter, Native.NdisApi.NDIS_PACKET_TYPE ndisPacketType)
	{
		return Native.NdisApi.SetHwPacketFilter(Handle.ThrowIfClosing(), networkAdapter.Handle, ndisPacketType);
	}

	/// <summary>
	/// Get the hardware packet filter.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <param name="hwPacketType">The resulting hardware packet filter.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool GetHwPacketFilter(NetworkAdapter networkAdapter, out Native.NdisApi.NDIS_PACKET_TYPE hwPacketType)
	{
		hwPacketType = Native.NdisApi.NDIS_PACKET_TYPE.NDIS_PACKET_TYPE_NONE;
		return Native.NdisApi.GetHwPacketFilter(Handle.ThrowIfClosing(), networkAdapter.Handle, ref hwPacketType);
	}

	/// <summary>
	/// Sets the event that is signaled when the hardware packet filter of the specified <see cref="networkAdapter" /> changes.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <param name="safeWaitHandle">The safe wait handle.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="ObjectDisposedException">This instance is disposed or the filter driver is closed.</exception>
	public bool SetHwPacketFilterEvent(NetworkAdapter networkAdapter, SafeWaitHandle safeWaitHandle)
	{
		lock (_lifecycleLock)
		{
			ThrowIfClosed();
			return Native.NdisApi.SetHwPacketFilterEvent(Handle, networkAdapter.Handle, safeWaitHandle);
		}
	}

	/// <summary>
	/// Resets the currently set hardware packet filter event.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool ResetHwPacketFilterEvent(NetworkAdapter networkAdapter)
	{
		return Native.NdisApi.SetHwPacketFilterEvent(Handle, networkAdapter.Handle, IntPtr.Zero);
	}

	/// <summary>
	/// Sets the packet filter table from a table with a single filter.
	/// </summary>
	/// <param name="filterTable">The filter table.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="ArgumentException">The table has more than one filter, only the first is part of a <see cref="Native.NdisApi.STATIC_FILTER_TABLE" /> passed by value.</exception>
	public bool SetPacketFilterTable(Native.NdisApi.STATIC_FILTER_TABLE filterTable)
	{
		if (filterTable.m_TableSize > 1)
			throw new ArgumentException("A filter table passed by value only contains its first filter, pass a pointer to the table or an array of filters instead.", nameof(filterTable));

		return Native.NdisApi.SetPacketFilterTable(Handle.ThrowIfClosing(), &filterTable);
	}

	/// <summary>
	/// Sets the packet filter table.
	/// </summary>
	/// <param name="filterTable">The filter table, see <see cref="CreateStaticFilterTable" />.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool SetPacketFilterTable(Native.NdisApi.STATIC_FILTER_TABLE* filterTable)
	{
		return Native.NdisApi.SetPacketFilterTable(Handle.ThrowIfClosing(), filterTable);
	}

	/// <summary>
	/// Sets the packet filter table to the specified <see cref="filters" />.
	/// </summary>
	/// <param name="filters">The filters, use <see cref="ResetPacketFilterTable" /> to remove all filters.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool SetPacketFilterTable(Native.NdisApi.STATIC_FILTER[] filters)
	{
		if (filters == null)
			throw new ArgumentNullException(nameof(filters));

		using MemoryUser memoryUser = UseMemory();

		Native.NdisApi.STATIC_FILTER_TABLE* filterTable = CreateStaticFilterTable((uint)filters.Length);

		try
		{
			filters.AsSpan().CopyTo(filterTable->StaticFilters);
			return Native.NdisApi.SetPacketFilterTable(Handle.ThrowIfClosing(), filterTable);
		}
		finally
		{
			DisposeObject(filterTable);
		}
	}

	/// <summary>
	/// Gets the packet filter table if it has at most one filter.
	/// </summary>
	/// <param name="staticFilterTable">The resulting filter table.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="InvalidOperationException">The table has more than one filter, use <see cref="GetPacketFilters" /> instead.</exception>
	public bool GetPacketFilterTable(out Native.NdisApi.STATIC_FILTER_TABLE staticFilterTable)
	{
		return GetSinglePacketFilterTable(false, out staticFilterTable);
	}

	/// <summary>
	/// Gets the filters of the packet filter table.
	/// </summary>
	/// <param name="filters">The resulting filters, empty if there are none.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool GetPacketFilters(out Native.NdisApi.STATIC_FILTER[] filters)
	{
		return GetPacketFilters(false, out filters);
	}

	/// <summary>
	/// Gets the filters of the packet filter table and resets their stats.
	/// </summary>
	/// <param name="filters">The resulting filters, empty if there are none.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool GetPacketFiltersResetStats(out Native.NdisApi.STATIC_FILTER[] filters)
	{
		return GetPacketFilters(true, out filters);
	}

	/// <summary>
	/// Gets the filters of the packet filter table.
	/// </summary>
	/// <param name="resetStats">If set to <c>true</c>, resets the stats.</param>
	/// <param name="filters">The resulting filters.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	private bool GetPacketFilters(bool resetStats, out Native.NdisApi.STATIC_FILTER[] filters)
	{
		SafeFilterDriverHandle handle = Handle;
		return GetPacketFilters(handle, GetPacketFilterTableSize(handle), resetStats, out filters);
	}

	/// <summary>
	/// Gets the filters of the packet filter table.
	/// </summary>
	/// <param name="handle">The handle.</param>
	/// <param name="tableSize">The size of the table, <c>-1</c> if unknown.</param>
	/// <param name="resetStats">If set to <c>true</c>, resets the stats.</param>
	/// <param name="filters">The resulting filters.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	private bool GetPacketFilters(SafeFilterDriverHandle handle, int tableSize, bool resetStats, out Native.NdisApi.STATIC_FILTER[] filters)
	{
		filters = Array.Empty<Native.NdisApi.STATIC_FILTER>();

		if (tableSize <= 0)
			return tableSize == 0;

		using MemoryUser memoryUser = UseMemory();

		Native.NdisApi.STATIC_FILTER_TABLE* filterTable = CreateStaticFilterTable((uint)tableSize);

		try
		{
			bool success = resetStats
				? Native.NdisApi.GetPacketFilterTableResetStats(handle.ThrowIfClosing(), filterTable)
				: Native.NdisApi.GetPacketFilterTable(handle.ThrowIfClosing(), filterTable);

			if (success)
				filters = filterTable->StaticFilters.ToArray();

			return success;
		}
		finally
		{
			DisposeObject(filterTable);
		}
	}

	/// <summary>
	/// Gets the packet filter table by value, which only has room for a single filter.
	/// </summary>
	/// <param name="resetStats">If set to <c>true</c>, resets the stats.</param>
	/// <param name="staticFilterTable">The resulting filter table.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	private bool GetSinglePacketFilterTable(bool resetStats, out Native.NdisApi.STATIC_FILTER_TABLE staticFilterTable)
	{
		staticFilterTable = default;

		SafeFilterDriverHandle handle = Handle;
		int tableSize = GetPacketFilterTableSize(handle);
		if (tableSize > 1)
			throw new InvalidOperationException($"The filter table has {tableSize} filters and only a single one can be returned by value, use {nameof(GetPacketFilters)} or {nameof(GetPacketFiltersResetStats)} instead.");

		if (!GetPacketFilters(handle, tableSize, resetStats, out Native.NdisApi.STATIC_FILTER[] filters))
			return false;

		if (filters.Length > 0)
		{
			staticFilterTable.m_TableSize = 1;
			staticFilterTable.m_StaticFilters = filters[0];
		}

		return true;
	}

	/// <summary>
	/// Sets the adapters startup mode.
	/// </summary>
	/// <param name="flags">The flags.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool SetAdaptersStartupMode(Native.NdisApi.MSTCP_FLAGS flags)
	{
		return Native.NdisApi.SetAdaptersStartupMode(flags);
	}

	/// <summary>
	/// Gets the adapter mode.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <param name="adapterMode">The adapter mode.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool GetAdapterMode(NetworkAdapter networkAdapter, out Native.NdisApi.ADAPTER_MODE adapterMode)
	{
		return GetAdapterMode(Handle, networkAdapter, out adapterMode);
	}

	/// <summary>
	/// Gets the adapter mode.
	/// </summary>
	/// <param name="handle">The handle.</param>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <param name="adapterMode">The adapter mode.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	private static bool GetAdapterMode(SafeFilterDriverHandle handle, NetworkAdapter networkAdapter, out Native.NdisApi.ADAPTER_MODE adapterMode)
	{
		adapterMode = new Native.NdisApi.ADAPTER_MODE { hAdapterHandle = networkAdapter.Handle };
		return Native.NdisApi.GetAdapterMode(handle.ThrowIfClosing(), ref adapterMode);
	}

	/// <summary>
	/// Gets the size of the packet filter table.
	/// </summary>
	/// <returns>The filter table size if valid, <c>-1</c> otherwise.</returns>
	public int GetPacketFilterTableSize()
	{
		return GetPacketFilterTableSize(Handle);
	}

	/// <summary>
	/// Gets the size of the packet filter table.
	/// </summary>
	/// <param name="handle">The handle.</param>
	/// <returns>The filter table size if valid, <c>-1</c> otherwise.</returns>
	private static int GetPacketFilterTableSize(SafeFilterDriverHandle handle)
	{
		uint tableSize = 0;
		if (Native.NdisApi.GetPacketFilterTableSize(handle.ThrowIfClosing(), ref tableSize))
			return (int)tableSize;

		return -1;
	}

	/// <summary>
	/// Gets the packet filter table if it has at most one filter and resets its stats.
	/// </summary>
	/// <param name="staticFilterTable">The resulting filter table.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	/// <exception cref="InvalidOperationException">The table has more than one filter, use <see cref="GetPacketFiltersResetStats" /> instead.</exception>
	public bool GetPacketFilterTableResetStats(out Native.NdisApi.STATIC_FILTER_TABLE staticFilterTable)
	{
		return GetSinglePacketFilterTable(true, out staticFilterTable);
	}

	/// <summary>
	/// Gets the ras links of the specified <see cref="networkAdapter" />.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <returns><see cref="Native.NdisApi.RAS_LINKS" />.</returns>
	public Native.NdisApi.RAS_LINKS GetRasLinks(NetworkAdapter networkAdapter)
	{
		IntPtr rasLinksPtr = Marshal.AllocHGlobal(Native.NdisApi.RAS_LINKS.Size);

		try
		{
			bool result = Native.NdisApi.GetRasLinks(Handle.ThrowIfClosing(), networkAdapter.Handle, rasLinksPtr);
			return result
				? Marshal.PtrToStructure<Native.NdisApi.RAS_LINKS>(rasLinksPtr)
				: default;
		}
		finally
		{
			Marshal.FreeHGlobal(rasLinksPtr);
		}
	}

	/// <summary>
	/// Adds the filter to the front of the packet filter table.
	/// </summary>
	/// <param name="filter">The filter.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool AddStaticFilterFront(ref Native.NdisApi.STATIC_FILTER filter)
	{
		return Native.NdisApi.AddStaticFilterFront(Handle.ThrowIfClosing(), ref filter);
	}

	/// <summary>
	/// Adds the filter to the back of the packet filter table.
	/// </summary>
	/// <param name="filter">The filter.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool AddStaticFilterBack(ref Native.NdisApi.STATIC_FILTER filter)
	{
		return Native.NdisApi.AddStaticFilterBack(Handle.ThrowIfClosing(), ref filter);
	}

	/// <summary>
	/// Inserts the filter at the specified position of the packet filter table.
	/// </summary>
	/// <param name="filter">The filter.</param>
	/// <param name="position">The position, filters with a lower position are applied first.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool InsertStaticFilter(ref Native.NdisApi.STATIC_FILTER filter, uint position)
	{
		return Native.NdisApi.InsertStaticFilter(Handle.ThrowIfClosing(), ref filter, position);
	}

	/// <summary>
	/// Removes the filter at the specified index of the packet filter table.
	/// </summary>
	/// <param name="index">The index of the filter.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool RemoveStaticFilter(uint index)
	{
		return Native.NdisApi.RemoveStaticFilter(Handle.ThrowIfClosing(), index);
	}

	/// <summary>
	/// Deletes the filter with the specified unique identifier.
	/// </summary>
	/// <param name="filterId">The <see cref="Native.NdisApi.STATIC_FILTER.m_ulUniqueFilterId" /> of the filter.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool DeleteStaticFilterById(ulong filterId)
	{
		return Native.NdisApi.DeleteStaticFilterById(Handle.ThrowIfClosing(), filterId);
	}

	/// <summary>
	/// Resets the packet filter table.
	/// </summary>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool ResetPacketFilterTable()
	{
		return Native.NdisApi.ResetPacketFilterTable(Handle.ThrowIfClosing());
	}

	/// <summary>
	/// Enables the packet filter cache.
	/// </summary>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool EnablePacketFilterCache()
	{
		return Native.NdisApi.EnablePacketFilterCache(Handle.ThrowIfClosing());
	}

	/// <summary>
	/// Disables the packet filter cache.
	/// </summary>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool DisablePacketFilterCache()
	{
		return Native.NdisApi.DisablePacketFilterCache(Handle.ThrowIfClosing());
	}

	/// <summary>
	/// Enables the packet fragment cache.
	/// </summary>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool EnablePacketFragmentCache()
	{
		return Native.NdisApi.EnablePacketFragmentCache(Handle.ThrowIfClosing());
	}

	/// <summary>
	/// Disables the packet fragment cache.
	/// </summary>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool DisablePacketFragmentCache()
	{
		return Native.NdisApi.DisablePacketFragmentCache(Handle.ThrowIfClosing());
	}

	/// <summary>
	/// Gets the effective size of the driver's intermediate buffer pool.
	/// </summary>
	/// <returns>The pool size if valid, <c>-1</c> otherwise.</returns>
	public int GetIntermediateBufferPoolSize()
	{
		uint size = 0;
		if (Native.NdisApi.GetIntermediateBufferPoolSize(Handle.ThrowIfClosing(), ref size))
			return (int)size;
		
		return -1;
	}

	/// <summary>
	/// Gets the configured pool size multiplier of the driver.
	/// </summary>
	/// <returns>The pool size multiplier, <c>0</c> if it isn't configured.</returns>
	public uint GetPoolSize()
	{
		return Native.NdisApi.GetPoolSize();
	}

	/// <summary>
	/// Sets the pool size multiplier of the driver.
	/// </summary>
	/// <param name="poolSize">The pool size multiplier, the pool contains 2048 packets for each step up to a maximum of 10.</param>
	/// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
	public bool SetPoolSize(uint poolSize)
	{
		return Native.NdisApi.SetPoolSize(poolSize);
	}

	/// <summary>
	/// Determines whether the network adapter is the NDISWAN IP interface.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <returns><c>true</c> if it is; otherwise, <c>false</c>.</returns>
	public bool IsNdiswanIp(NetworkAdapter networkAdapter)
	{
		return Native.NdisApi.IsNdiswanIp(networkAdapter.Name);
	}

	/// <summary>
	/// Determines whether the network adapter is the NDISWAN IPv6 interface.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <returns><c>true</c> if it is; otherwise, <c>false</c>.</returns>
	public bool IsNdiswanIpv6(NetworkAdapter networkAdapter)
	{
		return Native.NdisApi.IsNdiswanIpv6(networkAdapter.Name);
	}

	/// <summary>
	/// Determines whether the network adapter is the NDISWAN BH interface.
	/// </summary>
	/// <param name="networkAdapter">The network adapter.</param>
	/// <returns><c>true</c> if it is; otherwise, <c>false</c>.</returns>
	public bool IsNdiswanBh(NetworkAdapter networkAdapter)
	{
		return Native.NdisApi.IsNdiswanBh(networkAdapter.Name);
	}

	/// <summary>
	/// Recalculates the IP checksum of the packet.
	/// </summary>
	/// <param name="buffer">The buffer.</param>
	public void RecalculateIPChecksum(Native.NdisApi.INTERMEDIATE_BUFFER* buffer)
	{
		Native.NdisApi.RecalculateIPChecksum(buffer);
	}

	/// <summary>
	/// Recalculates the ICMP checksum of the packet.
	/// </summary>
	/// <param name="buffer">The buffer.</param>
	public void RecalculateICMPChecksum(Native.NdisApi.INTERMEDIATE_BUFFER* buffer)
	{
		Native.NdisApi.RecalculateICMPChecksum(buffer);
	}

	/// <summary>
	/// Recalculates the TCP checksum of the packet.
	/// </summary>
	/// <param name="buffer">The buffer.</param>
	public void RecalculateTCPChecksum(Native.NdisApi.INTERMEDIATE_BUFFER* buffer)
	{
		Native.NdisApi.RecalculateTCPChecksum(buffer);
	}

	/// <summary>
	/// Recalculates the UDP checksum of the packet.
	/// </summary>
	/// <param name="buffer">The buffer.</param>
	public void RecalculateUDPChecksum(Native.NdisApi.INTERMEDIATE_BUFFER* buffer)
	{
		Native.NdisApi.RecalculateUDPChecksum(buffer);
	}

	/// <summary>
	/// Gets the underlying pinned array for the specified <see cref="ptr" />.
	/// </summary>
	/// <param name="ptr">The pointer.</param>
	/// <returns><see cref="byte" />s.</returns>
	public byte[] GetPinnedArray(IntPtr ptr)
	{
		return _pinnedManagedArrayAllocator.GetArray(ptr);
	}

	/// <summary>
	/// Creates a new <see cref="Native.NdisApi.INTERMEDIATE_BUFFER" />.
	/// </summary>
	/// <returns><see cref="Native.NdisApi.INTERMEDIATE_BUFFER" />.</returns>
	public Native.NdisApi.INTERMEDIATE_BUFFER* CreateIntermediateBuffer()
	{
		using MemoryUser memoryUser = UseMemory();

		return (Native.NdisApi.INTERMEDIATE_BUFFER*)_pinnedManagedArrayAllocator.AllocateArray(IntermediateBufferSize);
	}

	/// <summary>
	/// Creates a new <see cref="Native.NdisApi.ETH_REQUEST" />.
	/// </summary>
	/// <remarks>The adapter handle still needs to be set.</remarks>
	/// <returns><see cref="Native.NdisApi.ETH_REQUEST" />.</returns>
	public Native.NdisApi.ETH_REQUEST* CreateEthRequest()
	{
		using MemoryUser memoryUser = UseMemory();

		var ethRequest = (Native.NdisApi.ETH_REQUEST*)_pinnedManagedArrayAllocator.AllocateArray(Native.NdisApi.ETH_REQUEST.Size);
		ethRequest->EthPacket.Buffer = _pinnedManagedArrayAllocator.AllocateArray(IntermediateBufferSize);
		return ethRequest;
	}

	/// <summary>
	/// Creates a new <see cref="Native.NdisApi.ETH_M_REQUEST" />.
	/// </summary>
	/// <param name="packetCount">The number of <see cref="Native.NdisApi.NDISRD_ETH_Packet" />s.</param>
	/// <returns><see cref="Native.NdisApi.ETH_M_REQUEST" />.</returns>
	/// <remarks>The adapter handle still needs to be set.</remarks>
	public Native.NdisApi.ETH_M_REQUEST* CreateEthMRequest(uint packetCount)
	{
		using MemoryUser memoryUser = UseMemory();

		IntPtr pinnedPtr = _pinnedManagedArrayAllocator.AllocateArray(Native.NdisApi.ETH_M_REQUEST.SizeOfHeader + (int)(packetCount * Native.NdisApi.NDISRD_ETH_Packet.Size));

		var ethMRequest = (Native.NdisApi.ETH_M_REQUEST*)pinnedPtr;
		ethMRequest->dwPacketsNumber = packetCount;

		Span<Native.NdisApi.NDISRD_ETH_Packet> packets = ethMRequest->EthPackets;
		for (int i = 0; i < packetCount; i++)
		{
			IntPtr allocateArray = _pinnedManagedArrayAllocator.AllocateArray(IntermediateBufferSize);

			packets[i] = new Native.NdisApi.NDISRD_ETH_Packet
			{
				Buffer = allocateArray
			};
		}

		return ethMRequest;
	}

	/// <summary>
	/// Creates a new <see cref="Native.NdisApi.FAST_IO_SECTION" />.
	/// </summary>
	/// <param name="intermediateBufferCount">The number of intermediate buffers.</param>
	/// <returns><see cref="Native.NdisApi.FAST_IO_SECTION" />.</returns>
	public Native.NdisApi.FAST_IO_SECTION* CreateFastIOSection(uint intermediateBufferCount)
	{
		using MemoryUser memoryUser = UseMemory();

		return (Native.NdisApi.FAST_IO_SECTION*)_pinnedManagedArrayAllocator.AllocateArray(Native.NdisApi.FAST_IO_SECTION_HEADER.Size + (int)(intermediateBufferCount * IntermediateBufferSize));
	}

	/// <summary>
	/// Creates a new <see cref="Native.NdisApi.PACKET_OID_DATA" /> with data of any size.
	/// </summary>
	/// <param name="oid">The OID.</param>
	/// <param name="data">The data to set, or an array with the size of the expected reply for a query.</param>
	/// <remarks>The adapter handle still needs to be set.</remarks>
	/// <returns><see cref="Native.NdisApi.PACKET_OID_DATA" />.</returns>
	public Native.NdisApi.PACKET_OID_DATA* CreatePacketOidData(uint oid, byte[] data)
	{
		if (data == null)
			throw new ArgumentNullException(nameof(data));

		using MemoryUser memoryUser = UseMemory();

		// Allocate at least the whole structure, so it can be copied by value and reused for up to its capacity.
		int size = Math.Max(sizeof(Native.NdisApi.PACKET_OID_DATA), Native.NdisApi.PACKET_OID_DATA.SizeOfHeader + data.Length);
		IntPtr pinnedPtr = _pinnedManagedArrayAllocator.AllocateArray(size);

		var packetOidData = (Native.NdisApi.PACKET_OID_DATA*)pinnedPtr;
		packetOidData->Oid = oid;
		packetOidData->Length = (uint)data.Length;
		Marshal.Copy(data, 0, (IntPtr)packetOidData->Data, data.Length);

		return packetOidData;
	}

	/// <summary>
	/// Creates a new <see cref="Native.NdisApi.STATIC_FILTER_TABLE" />.
	/// </summary>
	/// <param name="filterCount">The number of static filters.</param>
	/// <returns><see cref="Native.NdisApi.STATIC_FILTER_TABLE" />.</returns>
	public Native.NdisApi.STATIC_FILTER_TABLE* CreateStaticFilterTable(uint filterCount)
	{
		using MemoryUser memoryUser = UseMemory();

		IntPtr pinnedPtr = _pinnedManagedArrayAllocator.AllocateArray(Native.NdisApi.STATIC_FILTER_TABLE.SizeOfHeader + (int)(filterCount * Native.NdisApi.STATIC_FILTER.Size));

		var staticFilterTable = (Native.NdisApi.STATIC_FILTER_TABLE*)pinnedPtr;
		staticFilterTable->m_TableSize = filterCount;

		for (int i = 0; i < filterCount; i++)
			staticFilterTable->StaticFilters[i] = new Native.NdisApi.STATIC_FILTER();

		return staticFilterTable;
	}

	/// <summary>
	/// Clones the specified object.
	/// </summary>
	/// <param name="source">The source.</param>
	/// <param name="destination">The destination.</param>
	public void CloneObject(Native.NdisApi.INTERMEDIATE_BUFFER* source, Native.NdisApi.INTERMEDIATE_BUFFER* destination)
	{
		Kernel32.RtlMoveMemory((IntPtr)destination, (IntPtr)source, (uint)IntermediateBufferSize);
	}

	/// <summary>
	/// Clones the specified <see cref="source" />.
	/// </summary>
	/// <param name="source">The source.</param>
	/// <returns><see cref="Native.NdisApi.ETH_REQUEST" />.</returns>
	public Native.NdisApi.ETH_REQUEST* CloneObject(Native.NdisApi.ETH_REQUEST* source)
	{
		using MemoryUser memoryUser = UseMemory();

		Native.NdisApi.ETH_REQUEST* destination = CreateEthRequest();
		CloneObject(source, destination);

		return destination;
	}

	/// <summary>
	/// Clones the specified object.
	/// </summary>
	/// <param name="source">The source.</param>
	/// <param name="destination">The destination.</param>
	public void CloneObject(Native.NdisApi.ETH_REQUEST* source, Native.NdisApi.ETH_REQUEST* destination)
	{
		destination->hAdapterHandle = source->hAdapterHandle;

		Kernel32.RtlMoveMemory(destination->EthPacket.Buffer, source->EthPacket.Buffer, (uint)IntermediateBufferSize);
	}

	/// <summary>
	/// Clones the specified <see cref="source" />.
	/// </summary>
	/// <param name="source">The request.</param>
	/// <returns><see cref="Native.NdisApi.ETH_M_REQUEST" />.</returns>
	public Native.NdisApi.ETH_M_REQUEST* CloneObject(Native.NdisApi.ETH_M_REQUEST* source)
	{
		using MemoryUser memoryUser = UseMemory();

		Native.NdisApi.ETH_M_REQUEST* destination = CreateEthMRequest(source->dwPacketsNumber);
		CloneObject(source, destination);

		return destination;
	}

	/// <summary>
	/// Clones the specified object.
	/// </summary>
	/// <param name="source">The source.</param>
	/// <param name="destination">The destination.</param>
	public void CloneObject(Native.NdisApi.ETH_M_REQUEST* source, Native.NdisApi.ETH_M_REQUEST* destination)
	{
		destination->hAdapterHandle = source->hAdapterHandle;
		destination->dwPacketsSuccess = source->dwPacketsSuccess;
		destination->dwPacketsNumber = source->dwPacketsNumber;

		Span<Native.NdisApi.NDISRD_ETH_Packet> requestPackets = source->EthPackets;
		Span<Native.NdisApi.NDISRD_ETH_Packet> nextPackets = destination->EthPackets;

		for (int i = 0; i < source->dwPacketsNumber; i++)
			Kernel32.RtlMoveMemory(nextPackets[i].Buffer, requestPackets[i].Buffer, (uint)IntermediateBufferSize);
	}

	/// <summary>
	/// Disposes the specified <see cref="ptr" />.
	/// </summary>
	/// <param name="ptr">The pointer.</param>
	public void DisposeObject(IntPtr ptr)
	{
		_pinnedManagedArrayAllocator.FreeArray(ptr);
	}

	/// <summary>
	/// Disposes the specified <see cref="buffer" />.
	/// </summary>
	/// <param name="buffer">The buffer.</param>
	public void DisposeObject(Native.NdisApi.INTERMEDIATE_BUFFER* buffer)
	{
		_pinnedManagedArrayAllocator.FreeArray((IntPtr)buffer);
	}

	/// <summary>
	/// Disposes the specified <see cref="request" />.
	/// </summary>
	/// <param name="request">The request.</param>
	public void DisposeObject(Native.NdisApi.ETH_REQUEST* request)
	{
		// The request itself is read below, which isn't possible anymore once the memory is freed. Disposing this instance frees the request as well.
		if (!TryAddMemoryUser())
			return;

		using var memoryUser = new MemoryUser(this);

		_pinnedManagedArrayAllocator.FreeArray(request->EthPacket.Buffer);
		_pinnedManagedArrayAllocator.FreeArray((IntPtr)request);
	}

	/// <summary>
	/// Disposes the specified <see cref="request" />.
	/// </summary>
	/// <param name="request">The request.</param>
	public void DisposeObject(Native.NdisApi.ETH_M_REQUEST* request)
	{
		// The request itself is read below, which isn't possible anymore once the memory is freed. Disposing this instance frees the request as well.
		if (!TryAddMemoryUser())
			return;

		using var memoryUser = new MemoryUser(this);

		Span<Native.NdisApi.NDISRD_ETH_Packet> packets = request->EthPackets;

		for (int i = 0; i < packets.Length; i++)
		{
			if (packets[i].Buffer != IntPtr.Zero)
				_pinnedManagedArrayAllocator.FreeArray(packets[i].Buffer);
		}

		_pinnedManagedArrayAllocator.FreeArray((IntPtr)request);
	}

	/// <summary>
	/// Disposes the specified <see cref="packetOidData" />.
	/// </summary>
	/// <param name="packetOidData">The object.</param>
	public void DisposeObject(Native.NdisApi.PACKET_OID_DATA* packetOidData)
	{
		_pinnedManagedArrayAllocator.FreeArray((IntPtr)packetOidData);
	}

	/// <summary>
	/// Disposes the specified <see cref="staticFilterTable" />.
	/// </summary>
	/// <param name="staticFilterTable">The object.</param>
	public void DisposeObject(Native.NdisApi.STATIC_FILTER_TABLE* staticFilterTable)
	{
		_pinnedManagedArrayAllocator.FreeArray((IntPtr)staticFilterTable);
	}

	/// <summary>
	/// Zeroes the data of the specified <see cref="buffer" />.
	/// </summary>
	/// <param name="buffer">The buffer.</param>
	public void ZeroObject(Native.NdisApi.INTERMEDIATE_BUFFER* buffer)
	{
		Kernel32.RtlZeroMemory((IntPtr)buffer, IntermediateBufferSize);
	}

	/// <summary>
	/// Zeroes the data of the specified <see cref="request" />.
	/// </summary>
	/// <param name="request">The request.</param>
	public void ZeroObject(Native.NdisApi.ETH_REQUEST* request)
	{
		request->hAdapterHandle = IntPtr.Zero;

		if (request->EthPacket.Buffer != IntPtr.Zero)
			Kernel32.RtlZeroMemory(request->EthPacket.Buffer, IntermediateBufferSize);
	}

	/// <summary>
	/// Zeroes the data of the specified <see cref="request" />.
	/// </summary>
	/// <param name="request">The request.</param>
	public void ZeroObject(Native.NdisApi.ETH_M_REQUEST* request)
	{
		request->hAdapterHandle = IntPtr.Zero;
		request->dwPacketsSuccess = 0;

		// Keep the number of packets and their buffer pointers, as the request can't be used or disposed without these.
		foreach (Native.NdisApi.NDISRD_ETH_Packet packet in request->EthPackets)
		{
			if (packet.Buffer != IntPtr.Zero)
				Kernel32.RtlZeroMemory(packet.Buffer, IntermediateBufferSize);
		}
	}

	/// <summary>
	/// Determines whether the NdisApi DLL exists.
	/// </summary>
	/// <returns><c>true</c> if it exists; otherwise, <c>false</c>.</returns>
	private static bool NdisApiDllExists()
	{
		string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ndisapi.dll");
		return File.Exists(path);
	}

	/// <summary>
	/// A user of the memory of an instance, see <see cref="UseMemory" />.
	/// </summary>
	private readonly struct MemoryUser : IDisposable
	{
		private readonly NdisApi _ndisApi;

		/// <summary>
		/// Initializes a new instance of the <see cref="MemoryUser" /> struct.
		/// </summary>
		/// <param name="ndisApi">The instance, to which the user is already added.</param>
		public MemoryUser(NdisApi ndisApi)
		{
			_ndisApi = ndisApi;
		}

		/// <inheritdoc />
		public void Dispose()
		{
			_ndisApi.ReleaseMemory();
		}
	}
}