// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Services;

/// <summary>The codes of <see cref="JsonRpcException.Code"/> between System and the process of a service. A contract has codes of its own, from 1.</summary>
public static class ServiceErrorCodes
{
    /// <summary>The service cannot start. The message tells why.</summary>
    public const int StartFailed = 1;

    /// <summary>The service has failed while it ran, and its process ends. The message tells why.</summary>
    public const int Failed = 2;
}
