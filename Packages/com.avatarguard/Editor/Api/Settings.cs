using UnityEditor;

namespace AvatarGuard.Editor.Api
{
    /// <summary>User-configurable settings. Stored in EditorPrefs (not sensitive).</summary>
    public static class Settings
    {
        private const string API_URL_KEY = "AvatarGuard.ApiUrl";
        private const string EMAIL_KEY = "AvatarGuard.Email";
        private const string INSTALL_KEY = "AvatarGuard.InstallId";

        public static string ApiBaseUrl
        {
            get => EditorPrefs.GetString(API_URL_KEY, "https://avatars.vynx.cc");
            set => EditorPrefs.SetString(API_URL_KEY, value?.TrimEnd('/'));
        }

        public static string LastEmail
        {
            get => EditorPrefs.GetString(EMAIL_KEY, "");
            set => EditorPrefs.SetString(EMAIL_KEY, value);
        }

        // --- Per-install id -------------------------------------------------
        //
        // A random id, generated once and kept locally in EditorPrefs. It holds
        // NO information about your machine: not a hardware id, not your name,
        // not your OS. It exists only so the dashboard can tell one install from
        // another in your "Computers" list. We never read anything about the PC.
        public static string InstallId()
        {
            string v = EditorPrefs.GetString(INSTALL_KEY, "");
            if (string.IsNullOrEmpty(v))
            {
                v = System.Guid.NewGuid().ToString("N") + System.Guid.NewGuid().ToString("N"); // 64 hex
                EditorPrefs.SetString(INSTALL_KEY, v);
            }
            return v;
        }
    }
}
