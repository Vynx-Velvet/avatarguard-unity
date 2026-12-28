using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AvatarGuard.Editor.Api;
using AvatarGuard.Editor.Upload;
using UnityEditor;
using UnityEngine;

namespace AvatarGuard.Editor.Owner
{
    /// <summary>
    /// Account-bound owner license.
    ///
    /// Every /protect response includes a server-signed license tying the generated
    /// artifacts to the uploader's VRChat account. The plugin writes the license to
    /// an .avatarguard-license file next to the generated assets. The owner can then
    /// use "Tools → AvatarGuard → Verify Avatar Ownership" to ping the backend and
    /// confirm the current session account owns the avatar.
    ///
    /// This does NOT gate rendering (viewers in VRChat don't call our backend). It
    /// gates owner-only operations through our tooling: re-protect, re-download of
    /// key material, etc. Rippers cannot perform those operations because they lack
    /// a signed-in session matching the vrcUserId baked into the license.
    /// </summary>
    public static class OwnerLicense
    {
        public static string LicenseFileName = "owner.avatarguard-license";

        [Serializable]
        public class Record
        {
            public string license;
            public string vrcUserId;
        }

        [Serializable]
        public class VerifyRequest { public string license; }

        [Serializable]
        public class VerifyResponse { public bool ok; public string vrcUserId; public string blueprintId; public int revision; public long issuedAt; }

        /// <summary>Writes the license blob to disk next to the generated assets.</summary>
        public static void Save(string folder, string license, string vrcUserId)
        {
            if (string.IsNullOrEmpty(license) || string.IsNullOrEmpty(folder)) return;
            Directory.CreateDirectory(folder);
            var rec = new Record { license = license, vrcUserId = vrcUserId };
            File.WriteAllText(Path.Combine(folder, LicenseFileName), JsonUtility.ToJson(rec, true), Encoding.UTF8);
            AssetDatabase.Refresh();
        }

        public static Record Load(string folder)
        {
            try
            {
                string path = Path.Combine(folder, LicenseFileName);
                if (!File.Exists(path)) return null;
                return JsonUtility.FromJson<Record>(File.ReadAllText(path, Encoding.UTF8));
            }
            catch { return null; }
        }

        [MenuItem("Tools/AvatarGuard/Verify Avatar Ownership")]
        public static async void VerifySelected()
        {
            string folder = DiscoverFolderFromSelection();
            if (folder == null)
            {
                Debug.LogError("[AvatarGuard] Select a generated AvatarGuard asset or folder to verify.");
                return;
            }
            var rec = Load(folder);
            if (rec == null || string.IsNullOrEmpty(rec.license))
            {
                Debug.LogError("[AvatarGuard] No license file found at " + folder);
                return;
            }
            await Verify(rec);
        }

        public static async Task<bool> Verify(Record rec)
        {
            var api = new ApiClient(Settings.ApiBaseUrl)
            {
                SessionJwt = CredentialStore.Read("session"),
                DeviceSecret = CredentialStore.Read("device"),
            };
            if (string.IsNullOrEmpty(api.SessionJwt))
            {
                Debug.LogError("[AvatarGuard] Not signed in. Open the AvatarGuard window and sign in first.");
                return false;
            }
            var resp = await api.PostJson<VerifyRequest, VerifyResponse>(
                "/owner/verify-license",
                new VerifyRequest { license = rec.license });
            if (!resp.Ok)
            {
                Debug.LogError("[AvatarGuard] Ownership verification FAILED: " + resp.Error);
                return false;
            }
            Debug.Log("[AvatarGuard] Verified owner: " + resp.Body.vrcUserId
                + " | blueprint " + resp.Body.blueprintId
                + " | revision " + resp.Body.revision);
            return true;
        }

        private static string DiscoverFolderFromSelection()
        {
            var o = Selection.activeObject;
            if (o == null) return null;
            string p = AssetDatabase.GetAssetPath(o);
            if (string.IsNullOrEmpty(p)) return null;
            string abs = Path.GetFullPath(p);
            if (Directory.Exists(abs)) return abs;
            return Path.GetDirectoryName(abs);
        }
    }
}
