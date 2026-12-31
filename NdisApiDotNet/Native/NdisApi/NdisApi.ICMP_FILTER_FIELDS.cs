// ----------------------------------------------
// <copyright file="NdisApi.ICMP_FILTER_FIELDS.cs" company="NT Kernel">
//    Copyright (c) NT Kernel Resources / Contributors
//                      All Rights Reserved.
//                    http://www.ntkernel.com
//                      ndisrd@ntkernel.com
// </copyright>
// ----------------------------------------------

using System;

// ReSharper disable InconsistentNaming
// ReSharper disable CheckNamespace

namespace NdisApiDotNet.Native;

public static partial class NdisApi
{
    /// <summary>
    /// The ICMP filter fields used.
    /// </summary>
    [Flags]
    public enum ICMP_FILTER_FIELDS : uint
    {
        /// <summary>
        /// Match the ICMP type.
        /// </summary>
        ICMP_TYPE = 0x00000001,

        /// <summary>
        /// Match the ICMP code.
        /// </summary>
        ICMP_CODE = 0x00000002
    }
}