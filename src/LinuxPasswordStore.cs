using System.Runtime.InteropServices;

namespace HandyDb;

/// <summary>Паролите в Secret Service (GNOME Keyring или KWallet) през libsecret.</summary>
internal static class LinuxPasswordStore
{
    private const string Secret = "libsecret-1.so.0";
    private const string GLib = "libglib-2.0.so.0";
    // g_dbus_error_quark: SERVICE_UNKNOWN. Няма инсталирано хранилище.
    private const int ServiceUnknown = 2;

    private static readonly Lazy<IntPtr> Schema = new(CreateSchema);

    public static string? Read(Guid id) => Call(id, (schema, attributes) =>
    {
        var found = secret_password_lookupv_sync(schema, attributes, IntPtr.Zero, out var error);
        Check(error, allowMissing: true);
        if (found == IntPtr.Zero)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8(found);
        }
        finally
        {
            secret_password_free(found);
        }
    });

    public static void Write(Guid id, string password)
    {
        if (password.Contains('\0'))
            throw new InvalidOperationException(Tr("Паролата съдържа недопустим знак."));
        Call(id, (schema, attributes) =>
        {
            var stored = secret_password_storev_sync(schema, attributes, null, "Handy DB", password, IntPtr.Zero, out var error);
            Check(error);
            return stored ? "" : throw new InvalidOperationException(Tr("Записът беше отказан."));
        });
    }

    public static void Delete(Guid id) => Call(id, (schema, attributes) =>
    {
        secret_password_clearv_sync(schema, attributes, IntPtr.Zero, out var error);
        Check(error, allowMissing: true);
        return null;
    });

    private static string? Call(Guid id, Func<IntPtr, IntPtr, string?> action)
    {
        var key = IntPtr.Zero;
        var value = IntPtr.Zero;
        var attributes = IntPtr.Zero;
        try
        {
            var library = NativeLibrary.Load(GLib);
            key = Marshal.StringToCoTaskMemUTF8("connection");
            value = Marshal.StringToCoTaskMemUTF8(id.ToString("N"));
            attributes = g_hash_table_new(NativeLibrary.GetExport(library, "g_str_hash"), NativeLibrary.GetExport(library, "g_str_equal"));
            g_hash_table_insert(attributes, key, value);
            return action(Schema.Value, attributes);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new InvalidOperationException(Tr("липсва библиотеката libsecret-1-0."), error);
        }
        finally
        {
            if (attributes != IntPtr.Zero)
                g_hash_table_unref(attributes);
            Marshal.FreeCoTaskMem(key);
            Marshal.FreeCoTaskMem(value);
        }
    }

    /// <param name="allowMissing">Без хранилище няма запомнена парола, нито какво да се изтрие.</param>
    private static void Check(IntPtr error, bool allowMissing = false)
    {
        if (error == IntPtr.Zero)
            return;
        var found = Marshal.PtrToStructure<GError>(error);
        var missing = found.Code == ServiceUnknown && found.Domain == g_quark_from_string("g-dbus-error-quark");
        var message = Marshal.PtrToStringUTF8(found.Message);
        g_error_free(error);
        if (missing && allowMissing)
            return;
        throw new InvalidOperationException(missing ? Tr("няма инсталиран ключодържател, например gnome-keyring.") : message);
    }

    // SecretSchema: име, флагове, до 32 двойки (име, вид) и запазени полета, общо под 600 байта. Паметта остава до края на програмата.
    private static IntPtr CreateSchema()
    {
        var schema = Marshal.AllocHGlobal(1024);
        Marshal.Copy(new byte[1024], 0, schema, 1024);
        Marshal.WriteIntPtr(schema, 0, Marshal.StringToCoTaskMemUTF8("net.handydb.Password"));
        // SECRET_SCHEMA_DONT_MATCH_NAME: GNOME Keyring не намира по името на схемата, докато е заключен, и не иска да се отключи.
        Marshal.WriteInt32(schema, IntPtr.Size, 2);
        Marshal.WriteIntPtr(schema, 2 * IntPtr.Size, Marshal.StringToCoTaskMemUTF8("connection"));
        return schema;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GError
    {
        public uint Domain;
        public int Code;
        public IntPtr Message;
    }

    [DllImport(Secret)]
    private static extern IntPtr secret_password_lookupv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

    [DllImport(Secret)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool secret_password_storev_sync(IntPtr schema, IntPtr attributes,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? collection, [MarshalAs(UnmanagedType.LPUTF8Str)] string label,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string password, IntPtr cancellable, out IntPtr error);

    [DllImport(Secret)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool secret_password_clearv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

    [DllImport(Secret)]
    private static extern void secret_password_free(IntPtr password);

    [DllImport(GLib)]
    private static extern IntPtr g_hash_table_new(IntPtr hash, IntPtr equal);

    [DllImport(GLib)]
    private static extern int g_hash_table_insert(IntPtr table, IntPtr key, IntPtr value);

    [DllImport(GLib)]
    private static extern void g_hash_table_unref(IntPtr table);

    [DllImport(GLib)]
    private static extern uint g_quark_from_string([MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [DllImport(GLib)]
    private static extern void g_error_free(IntPtr error);
}
