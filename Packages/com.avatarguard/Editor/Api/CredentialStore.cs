using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace AvatarGuard.Editor.Api
{
    /// <summary>
    /// Device-wide secret storage using Windows Credential Manager when available,
    /// falling back to EditorPrefs for cross-platform dev use. Device secrets
    /// stored here NEVER leave the machine except as an outgoing header on
    /// requests to the AvatarGuard backend.
    ///
    /// Why Credential Manager: an attacker who copies the Unity project folder
    /// doesn't get the device secret (it's not in the project). Combined with
    /// server-side device enrollment (new machine fingerprint triggers
    /// re-enrollment), this breaks "steal the project, upload as them".
    /// </summary>
    public static class CredentialStore
    {
        private const string VENDOR = "AvatarGuard";

        public static void Store(string key, string value)
        {
#if UNITY_EDITOR_WIN
            if (WindowsCredManager.Write(VENDOR + ":" + key, value)) return;
#endif
            EditorPrefs.SetString(VENDOR + ":" + key, value);
        }

        public static string Read(string key)
        {
#if UNITY_EDITOR_WIN
            string v = WindowsCredManager.Read(VENDOR + ":" + key);
            if (!string.IsNullOrEmpty(v)) return v;
#endif
            return EditorPrefs.GetString(VENDOR + ":" + key, null);
        }

        public static void Delete(string key)
        {
#if UNITY_EDITOR_WIN
            WindowsCredManager.Delete(VENDOR + ":" + key);
#endif
            EditorPrefs.DeleteKey(VENDOR + ":" + key);
        }
    }

#if UNITY_EDITOR_WIN
    internal static class WindowsCredManager
    {
        // Windows Credential Manager PInvoke. Avoids exposing secrets to users
        // of ProcessExplorer-style tools.

        private const uint CRED_TYPE_GENERIC = 1;
        private const uint CRED_PERSIST_LOCAL_MACHINE = 2;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct CREDENTIAL
        {
            public uint Flags;
            public uint Type;
            public IntPtr TargetName;
            public IntPtr Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public IntPtr TargetAlias;
            public IntPtr UserName;
        }

        [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWrite([In] ref CREDENTIAL userCredential, uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredRead(string target, uint type, int reservedFlag, out IntPtr credentialPtr);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CredFree([In] IntPtr credentialPtr);

        [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredDelete(string target, uint type, int flags);

        public static bool Write(string target, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            IntPtr blobPtr = Marshal.AllocHGlobal(bytes.Length);
            IntPtr targetPtr = Marshal.StringToHGlobalUni(target);
            IntPtr userPtr = Marshal.StringToHGlobalUni(target);
            try
            {
                Marshal.Copy(bytes, 0, blobPtr, bytes.Length);
                var cred = new CREDENTIAL
                {
                    Type = CRED_TYPE_GENERIC,
                    TargetName = targetPtr,
                    CredentialBlobSize = (uint)bytes.Length,
                    CredentialBlob = blobPtr,
                    Persist = CRED_PERSIST_LOCAL_MACHINE,
                    UserName = userPtr,
                };
                return CredWrite(ref cred, 0);
            }
            catch { return false; }
            finally
            {
                Marshal.FreeHGlobal(blobPtr);
                Marshal.FreeHGlobal(targetPtr);
                Marshal.FreeHGlobal(userPtr);
            }
        }

        public static string Read(string target)
        {
            IntPtr credPtr;
            if (!CredRead(target, CRED_TYPE_GENERIC, 0, out credPtr)) return null;
            try
            {
                var cred = Marshal.PtrToStructure<CREDENTIAL>(credPtr);
                byte[] bytes = new byte[cred.CredentialBlobSize];
                Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
                return Encoding.UTF8.GetString(bytes);
            }
            finally { CredFree(credPtr); }
        }

        public static bool Delete(string target)
        {
            return CredDelete(target, CRED_TYPE_GENERIC, 0);
        }
    }
#endif

    /// <summary>
    /// Project-scoped secret storage. The project secret is XOR-encrypted
    /// with the device secret before being written to
    /// ProjectSettings/AvatarGuard/project.secret. Copying the project to a
    /// different machine yields a project secret that doesn't decrypt.
    /// </summary>
    public static class ProjectSecretStore
    {
        public static readonly string FilePath =
            Path.Combine(Directory.GetCurrentDirectory(), "ProjectSettings", "AvatarGuard", "project.secret");

        public static void Store(string deviceSecret, string projectSecret, string projectId)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            byte[] keyBytes = Encoding.UTF8.GetBytes(deviceSecret);
            byte[] plain = Encoding.UTF8.GetBytes(projectId + "\n" + projectSecret);
            byte[] enc = Xor(plain, keyBytes);
            File.WriteAllBytes(FilePath, enc);
        }

        public static (string projectId, string projectSecret) TryLoad(string deviceSecret)
        {
            if (!File.Exists(FilePath)) return (null, null);
            try
            {
                byte[] enc = File.ReadAllBytes(FilePath);
                byte[] keyBytes = Encoding.UTF8.GetBytes(deviceSecret);
                byte[] plain = Xor(enc, keyBytes);
                string text = Encoding.UTF8.GetString(plain);
                int split = text.IndexOf('\n');
                if (split <= 0) return (null, null);
                return (text.Substring(0, split), text.Substring(split + 1));
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[AvatarGuard] project secret load failed: " + ex.Message);
                return (null, null);
            }
        }

        public static void Delete()
        {
            try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
        }

        private static byte[] Xor(byte[] data, byte[] key)
        {
            byte[] result = new byte[data.Length];
            for (int i = 0; i < data.Length; i++) result[i] = (byte)(data[i] ^ key[i % key.Length]);
            return result;
        }
    }
}
