// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using JIM.Models.Operations;

namespace JIM.Utilities;

/// <summary>
/// Reads, from inside the process, which OpenSSL providers are active, whether algorithms are fetched with
/// <c>fips=yes</c> by default, and the FIPS provider's version.
/// </summary>
/// <remarks>
/// .NET has no API for this, so it asks the OpenSSL library .NET itself loaded (<c>libcrypto.so.3</c>, resolved the
/// same way, so the image's FIPS build when the entrypoint put the process in FIPS mode). A hash is computed first so
/// that .NET has initialised OpenSSL, configuration included, before anything is read. On a platform without OpenSSL 3
/// (Windows, macOS) it reads nothing active. See issue #256.
/// </remarks>
public static class OpenSslFipsProbe
{
    private const string LibCrypto = "libcrypto.so.3";

    // OSSL_PARAM_UTF8_PTR, from OpenSSL's core.h.
    private const uint OsslParamUtf8Ptr = 6;

    /// <summary>
    /// Reads the process's OpenSSL.
    /// </summary>
    public static FipsProviderReading Read()
    {
        if (!OperatingSystem.IsLinux())
            return FipsProviderReading.Unavailable;

        try
        {
            // Make .NET load and initialise OpenSSL (configuration included) before it is read.
            SHA256.HashData([0]);

            var fipsActive = Native.OSSL_PROVIDER_available(IntPtr.Zero, "fips") == 1;
            return new FipsProviderReading
            {
                FipsProviderActive = fipsActive,
                DefaultProviderActive = Native.OSSL_PROVIDER_available(IntPtr.Zero, "default") == 1,
                FipsPropertyDefault = Native.EVP_default_properties_is_fips_enabled(IntPtr.Zero) == 1,
                FipsProviderVersion = fipsActive ? ReadFipsProviderVersion() : null
            };
        }
        catch (DllNotFoundException)
        {
            return FipsProviderReading.Unavailable;
        }
        catch (EntryPointNotFoundException)
        {
            // An OpenSSL older than 3.0 has no providers.
            return FipsProviderReading.Unavailable;
        }
    }

    private static string? ReadFipsProviderVersion()
    {
        // The provider is already active, so loading it only takes another reference, released below.
        var provider = Native.OSSL_PROVIDER_load(IntPtr.Zero, "fips");
        if (provider == IntPtr.Zero)
            return null;

        var key = Marshal.StringToHGlobalAnsi("version");
        var value = Marshal.AllocHGlobal(IntPtr.Size);
        var parameters = Marshal.AllocHGlobal(Marshal.SizeOf<OsslParam>() * 2);
        try
        {
            Marshal.WriteIntPtr(value, IntPtr.Zero);
            Marshal.StructureToPtr(new OsslParam { Key = key, DataType = OsslParamUtf8Ptr, Data = value, DataSize = (nuint)IntPtr.Size }, parameters, false);
            // The array ends with an all-zero entry.
            Marshal.StructureToPtr(default(OsslParam), parameters + Marshal.SizeOf<OsslParam>(), false);

            return Native.OSSL_PROVIDER_get_params(provider, parameters) == 1
                ? Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(value))
                : null;
        }
        finally
        {
            Marshal.FreeHGlobal(parameters);
            Marshal.FreeHGlobal(value);
            Marshal.FreeHGlobal(key);
            Native.OSSL_PROVIDER_unload(provider);
        }
    }

    // OpenSSL's OSSL_PARAM.
    [StructLayout(LayoutKind.Sequential)]
    private struct OsslParam
    {
        public IntPtr Key;
        public uint DataType;
        public IntPtr Data;
        public nuint DataSize;
        public nuint ReturnSize;
    }

    private static class Native
    {
        [DllImport(LibCrypto, CallingConvention = CallingConvention.Cdecl)]
        public static extern int OSSL_PROVIDER_available(IntPtr libraryContext, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        [DllImport(LibCrypto, CallingConvention = CallingConvention.Cdecl)]
        public static extern int EVP_default_properties_is_fips_enabled(IntPtr libraryContext);

        [DllImport(LibCrypto, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr OSSL_PROVIDER_load(IntPtr libraryContext, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        [DllImport(LibCrypto, CallingConvention = CallingConvention.Cdecl)]
        public static extern int OSSL_PROVIDER_unload(IntPtr provider);

        [DllImport(LibCrypto, CallingConvention = CallingConvention.Cdecl)]
        public static extern int OSSL_PROVIDER_get_params(IntPtr provider, IntPtr parameters);
    }
}
