using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace Netch.Interops;

public static class Redirector
{
    public enum NameList
    {
        AIO_FILTERLOOPBACK,
        AIO_FILTERINTRANET, // LAN
        AIO_FILTERPARENT,
        AIO_FILTERICMP,
        AIO_FILTERTCP,
        AIO_FILTERUDP,
        AIO_FILTERDNS,

        AIO_ICMPING,

        AIO_DNSONLY,
        AIO_DNSPROX,
        AIO_DNSHOST,
        AIO_DNSPORT,

        AIO_TGTHOST,
        AIO_TGTPORT,
        AIO_TGTUSER,
        AIO_TGTPASS,

        AIO_CLRNAME,
        AIO_ADDNAME,
        AIO_BYPNAME,

        AIO_CLRIP,
        AIO_ADDIP,
        AIO_BYPIP,

        AIO_TRACKCONNECTIONS,
        AIO_TRACKUNMATCHED,

        AIO_BEGINRULES,
        AIO_COMMITRULES,
        AIO_ROUTE
    }

    public static bool Dial(NameList name, bool value) => Dial(name, value ? "true" : "false");

    public static bool Dial(NameList name, string value)
    {
        Log.Verbose("[Redirector] Dial {Name}: {Value}", name,
            name is NameList.AIO_TGTUSER or NameList.AIO_TGTPASS ? "[redacted]" : value);
        return aio_dial(name, value);
    }

    // The stage is a static ASCII literal owned by Redirector.bin.
    [StructLayout(LayoutKind.Sequential)]
    private struct InitError
    {
        public IntPtr Stage;
        public int Code;
        public int Rule;
    }

    internal readonly record struct InitFailure(string Stage, int Code, int Rule);

    internal static Task<InitFailure?> InitAsync() => Task.Run<InitFailure?>(() =>
    {
        if (aio_init_ex(out var error))
            return null;

        return new InitFailure(Marshal.PtrToStringUTF8(error.Stage) ?? "aio_init", error.Code, error.Rule);
    });

    public static Task FreeAsync()
    {
        return Task.Run(aio_free);
    }

    /// <summary>
    ///     Bytes forwarded by the redirector (TCP and UDP), by direction.
    /// </summary>
    public static (ulong Download, ulong Upload) GetTrafficBytes() => (aio_getDL(), aio_getUP());

    private static int _connectionsCapacity;
    private static int _eventsCapacity;

    public static string GetConnectionsJson() => ReadJsonUtf8(aio_getConnectionsJson, ref _connectionsCapacity);

    public static string DrainConnectionEventsJson(ulong afterSeq) =>
        ReadJsonUtf8((buf, cap) => aio_drainConnectionEventsJson(afterSeq, buf, cap), ref _eventsCapacity);

    public static bool CloseConnection(ulong connId) => aio_closeConnection(connId);

    public static void CloseAllConnections() => aio_closeAllConnections();

    public static void ClearClosedConnections() => aio_clearClosedConnections();

    internal static string ReadJsonUtf8(Func<byte[], int, int> reader, ref int capacityHint)
    {
        // A native size query also builds the full JSON. Share only a size hint, never a writable buffer.
        var capacity = Math.Max(4096, Volatile.Read(ref capacityHint));
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(capacity);
            try
            {
                var length = reader(buffer, buffer.Length);
                if (length <= 0 || length >= Array.MaxLength)
                    return string.Empty;

                // The native result excludes the NUL. On an exact fit no bytes were written.
                if (length < buffer.Length)
                {
                    Volatile.Write(ref capacityHint, length + 1);
                    return Encoding.UTF8.GetString(buffer, 0, length);
                }

                capacity = length + 1;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        return string.Empty;
    }

    private const string Redirector_bin = "Redirector.bin";

    /// <summary>
    ///     Every export imported below. A Redirector.bin from an older release lacks some of them
    ///     and also rejects newer <see cref="NameList" /> options.
    /// </summary>
    internal static readonly string[] RequiredExports =
    [
        nameof(aio_register),
        nameof(aio_unregister),
        nameof(aio_dial),
        nameof(aio_init_ex),
        nameof(aio_free),
        nameof(aio_getUP),
        nameof(aio_getDL),
        nameof(aio_getConnectionsJson),
        nameof(aio_drainConnectionEventsJson),
        nameof(aio_closeConnection),
        nameof(aio_closeAllConnections),
        nameof(aio_clearClosedConnections)
    ];

    [DllImport(Redirector_bin, CallingConvention = CallingConvention.Cdecl)]
    public static extern bool aio_register([MarshalAs(UnmanagedType.LPWStr)] string value);

    [DllImport(Redirector_bin, CallingConvention = CallingConvention.Cdecl)]
    public static extern bool aio_unregister([MarshalAs(UnmanagedType.LPWStr)] string value);

    [DllImport(Redirector_bin, CallingConvention = CallingConvention.Cdecl)]
    private static extern bool aio_dial(NameList name, [MarshalAs(UnmanagedType.LPWStr)] string value);

    [DllImport(Redirector_bin, CallingConvention = CallingConvention.Cdecl)]
    private static extern bool aio_init_ex(out InitError error);

    [DllImport(Redirector_bin, CallingConvention = CallingConvention.Cdecl)]
    private static extern void aio_free();

    [DllImport(Redirector_bin, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong aio_getUP();

    [DllImport(Redirector_bin, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong aio_getDL();

    [DllImport(Redirector_bin, CallingConvention = CallingConvention.Cdecl)]
    private static extern int aio_getConnectionsJson(byte[]? buffer, int capacity);

    [DllImport(Redirector_bin, CallingConvention = CallingConvention.Cdecl)]
    private static extern int aio_drainConnectionEventsJson(ulong afterSeq, byte[]? buffer, int capacity);

    [DllImport(Redirector_bin, CallingConvention = CallingConvention.Cdecl)]
    private static extern bool aio_closeConnection(ulong connId);

    [DllImport(Redirector_bin, CallingConvention = CallingConvention.Cdecl)]
    private static extern void aio_closeAllConnections();

    [DllImport(Redirector_bin, CallingConvention = CallingConvention.Cdecl)]
    private static extern void aio_clearClosedConnections();
}
