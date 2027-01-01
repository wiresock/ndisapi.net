# Regression tests

## Driver names

On Windows x64 with the .NET 8 SDK (or a newer SDK with the .NET 8 runtime
and targeting pack) and Visual Studio C++ build tools, run from the repository:

```powershell
powershell -NoProfile -ExecutionPolicy RemoteSigned -File tests/Run-DriverNameTests.ps1
```

This dependency-free console suite calls the public `NdisApi.Open`, `Reopen`
and `Close` methods through their real P/Invoke declarations. It builds an
isolated test `ndisapi.dll` next to the test executable, so no installed packet
filter driver, administrator rights, or network traffic is needed. Do not copy
this test DLL into an application or driver installation.

The tests use literal expected bytes for default UTF-16LE, legacy Latin-1,
explicit encodings, empty strings and names already ending in NUL. The native
API accepts only a pointer and gives the test DLL no allocation length. To
avoid reading outside an unterminated allocation, the tests first check the
managed buffer retained for `Reopen` using reflection, then have the native
stub compare those bytes during `Reopen`. Removing name termination makes
these checks fail deterministically, even if adjacent heap memory is zero.
The suite also checks null arguments and invalid native handles.

## Interop

```powershell
powershell -NoProfile -ExecutionPolicy RemoteSigned -File tests/Run-DriverNameTests.ps1 -Suite InteropTests
```

This suite has the same requirements and uses its own test `ndisapi.dll`, which
declares the ndisapi 3.8.4 static filter layout independently of the C# structures.
It covers:

- static filter tables, single filters, ICMP filters and IPv4 byte order
- packet batches, and the count and last error after a failure
- OID requests with local and allocated structures
- Fast I/O sections, events and buffers while closing, reopening and disposing,
  also during a native call on another thread
- operations with more than one native call while reopening
- adapter names

It does not test the driver itself. The test DLL also accepts Fast I/O and unsorted
packets in 32-bit processes, which the real `ndisapi.dll` refuses on 64-bit Windows.

## 32-bit

Both suites run as x64 by default. Add `-Platform x86` to run one as a 32-bit process:

```powershell
powershell -NoProfile -ExecutionPolicy RemoteSigned -File tests/Run-DriverNameTests.ps1 -Suite InteropTests -Platform x86
```

This build includes its own .NET 8 runtime, which is downloaded from NuGet the first
time, so no 32-bit .NET installation is needed.
