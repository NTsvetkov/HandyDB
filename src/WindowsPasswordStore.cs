using System.ComponentModel;
using System.Runtime.InteropServices;

namespace HandyDb;

internal static class WindowsPasswordStore
{
    private const uint Generic = 1;
    private const uint LocalMachine = 2;
    private const int NotFound = 1168;
    private const int MaxBlobBytes = 2560;

    private static string Target(Guid id) => $"HandyDb:MySql:{id:N}";

    public static string? Read(Guid id)
    {
        if (!CredRead(Target(id), Generic, 0, out var pointer))
        {
            var error = Marshal.GetLastPInvokeError();
            return error == NotFound ? null : throw new Win32Exception(error);
        }

        try
        {
            var entry = Marshal.PtrToStructure<Credential>(pointer);
            if (entry.BlobSize > MaxBlobBytes || entry.BlobSize % sizeof(char) != 0 ||
                (entry.BlobSize > 0 && entry.Blob == IntPtr.Zero))
                throw new InvalidOperationException(Tr("Записът за паролата е невалиден."));

            return entry.BlobSize == 0 ? "" :
                Marshal.PtrToStringUni(entry.Blob, (int)entry.BlobSize / sizeof(char));
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public static void Write(Guid id, string password)
    {
        if (password.Length > MaxBlobBytes / sizeof(char))
            throw new InvalidOperationException(Tr("Паролата е прекалено дълга за хранилището на Windows."));

        var target = Marshal.StringToCoTaskMemUni(Target(id));
        try
        {
            var buffer = Marshal.StringToCoTaskMemUni(password);
            try
            {
                var entry = new Credential
                {
                    Type = Generic, TargetName = target, Persist = LocalMachine,
                    BlobSize = (uint)(password.Length * sizeof(char)), Blob = buffer
                };
                if (!CredWrite(ref entry, 0))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            finally
            {
                for (var index = 0; index < password.Length; index++)
                    Marshal.WriteInt16(buffer, index * sizeof(char), 0);
                Marshal.FreeCoTaskMem(buffer);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(target);
        }
    }

    public static void Delete(Guid id)
    {
        if (!CredDelete(Target(id), Generic, 0))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error != NotFound)
                throw new Win32Exception(error);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(IntPtr buffer);
}
