// ----------------------------------------------
// <copyright file="NdisApi.PACKET_OID_DATA.cs" company="NT Kernel">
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
    /// Used for passing a NDIS_REQUEST to the driver.
    /// </summary>
    /// <remarks>
    /// This has room for <see cref="DataCapacity" /> bytes of data. Use <see cref="NdisApiDotNet.NdisApi.CreatePacketOidData" /> for more.
    /// Do not copy a smaller allocation by value, as that reads the full size of the structure.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public unsafe struct PACKET_OID_DATA
    {
        /// <summary>
        /// The number of bytes that fit in <see cref="Data" />.
        /// </summary>
        public const int DataCapacity = 256;

        /// <summary>
        /// The adapter handle.
        /// </summary>
        public IntPtr hAdapterHandle;

        /// <summary>
        /// The OID.
        /// </summary>
        public uint Oid;

        /// <summary>
        /// The length of the <see cref="Data" />.
        /// </summary>
        public uint Length;

        /// <summary>
        /// The data.
        /// </summary>
        public fixed byte Data[DataCapacity];

        /// <summary>
        /// Gets or sets the <see cref="byte" /> at the specified index.
        /// </summary>
        /// <param name="index">The index.</param>
        /// <returns><see cref="byte" />.</returns>
        public byte this[int index]
        {
            get => Data[index];
            set => Data[index] = value;
        }

        /// <summary>
        /// Gets the data.
        /// </summary>
        /// <remarks>
        /// This reads <see cref="Length" /> bytes. For more than <see cref="DataCapacity" /> bytes, call this through the pointer from
        /// <see cref="NdisApiDotNet.NdisApi.CreatePacketOidData" />: a copy of the structure only contains the first <see cref="DataCapacity" /> bytes,
        /// so this would return unrelated memory for the rest.
        /// </remarks>
        /// <returns><see cref="byte" />s.</returns>
        public byte[] GetData()
        {
            uint dataSize = Length;
            byte[] data = new byte[dataSize];

            for (int i = 0; i < dataSize; i++)
            {
                data[i] = Data[i];
            }

            return data;
        }

        /// <summary>
        /// Sets the data.
        /// </summary>
        /// <param name="data">The data.</param>
        /// <exception cref="ArgumentException">The data is larger than <see cref="DataCapacity" />.</exception>
        public void SetData(byte[] data)
        {
            if (data.Length > DataCapacity)
                throw new ArgumentException($"The data can't be larger than {DataCapacity} bytes, use {nameof(NdisApiDotNet.NdisApi.CreatePacketOidData)} for more.", nameof(data));

            for (int i = 0; i < data.Length; i++)
            {
                Data[i] = data[i];
            }

            Length = (uint) data.Length;
        }

        /// <summary>
        /// Sets the data.
        /// </summary>
        /// <param name="data">The data.</param>
        public void SetData(short data)
        {
            fixed (byte* d = Data)
            {
                short* c = (short*) d;
                *c = data;
            }

            Length = 2;
        }

        /// <summary>
        /// Sets the data.
        /// </summary>
        /// <param name="data">The data.</param>
        public void SetData(ushort data)
        {
            fixed (byte* d = Data)
            {
                ushort* c = (ushort*) d;
                *c = data;
            }

            Length = 2;
        }

        /// <summary>
        /// Sets the data.
        /// </summary>
        /// <param name="data">The data.</param>
        public void SetData(int data)
        {
            fixed (byte* d = Data)
            {
                int* c = (int*) d;
                *c = data;
            }

            Length = 4;
        }

        /// <summary>
        /// Sets the data.
        /// </summary>
        /// <param name="data">The data.</param>
        public void SetData(uint data)
        {
            fixed (byte* d = Data)
            {
                uint* c = (uint*) d;
                *c = data;
            }

            Length = 4;
        }

        /// <summary>
        /// Sets the data.
        /// </summary>
        /// <param name="data">The data.</param>
        public void SetData(long data)
        {
            fixed (byte* d = Data)
            {
                long* c = (long*) d;
                *c = data;
            }

            Length = 8;
        }

        /// <summary>
        /// Sets the data.
        /// </summary>
        /// <param name="data">The data.</param>
        public void SetData(ulong data)
        {
            fixed (byte* d = Data)
            {
                ulong* c = (ulong*) d;
                *c = data;
            }

            Length = 8;
        }

        /// <summary>
        /// The size of <see cref="PACKET_OID_DATA" /> without the <see cref="Data" />
        /// </summary>
        public static int SizeOfHeader = (int)Marshal.OffsetOf<PACKET_OID_DATA>(nameof(Data));
    }
}