using System.Runtime.InteropServices;

namespace EitHost.Core.Storage.Hdf5;

/// <summary>
/// The shipped native HDF5 library expects UTF-8 filenames. HDF.PInvoke's
/// ANSI bindings use the Windows code page, which depends on the computer.
/// Keep the original HDF5 handles, flags, file-access properties and gate.
/// </summary>
internal static class Hdf5NativeFile
{
    [DllImport("hdf5.dll", EntryPoint = "H5Fcreate", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    internal static extern long Create([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint flags,
        long creationProperties, long accessProperties);

    [DllImport("hdf5.dll", EntryPoint = "H5Fopen", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    internal static extern long Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint flags, long accessProperties);
}
