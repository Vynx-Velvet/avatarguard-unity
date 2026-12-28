using System.Threading.Tasks;
using AvatarGuard.Editor.Api;
using AvatarGuard.Editor.Enrollment;
using UnityEditor;
using UnityEngine;

namespace AvatarGuard.Editor.UI
{
    /// <summary>
    /// Main dockable editor window.
    ///
    /// One button, "Connect", takes you from nothing to ready: it signs you in
    /// with your email (via your browser) and silently sets up this computer and
    /// this project. There are no separate enrollment steps and no extra approval
    /// emails. The only thing you ever type is your email address, and the only
    /// email you approve is the one sent each time you protect an avatar.
    /// </summary>
    public class AvatarGuardWindow : EditorWindow
    {
        private string apiUrl;
        private string sessionJwt;
        private string sessionEmail;
        private string deviceSecret;
        private string deviceId;
        private string projectSecret;
        private string projectId;
        private string status = "Not connected yet.";
        private bool busy;
        private bool showAdvanced;

        // Device-code login state (shown while you finish signing in).
        private string pendingUserCode;
        private string pendingVerificationUrl;

        [MenuItem("Tools/AvatarGuard/Open Window")]
        public static void Open()
        {
            var w = GetWindow<AvatarGuardWindow>(utility: false, title: "AvatarGuard", focus: true);
            w.minSize = new Vector2(420, 420);
        }

        private void OnEnable()
        {
            apiUrl = Settings.ApiBaseUrl;
            sessionJwt = CredentialStore.Read("session");
            sessionEmail = Settings.LastEmail;
            deviceSecret = CredentialStore.Read("device");
            deviceId = CredentialStore.Read("deviceId");
            if (!string.IsNullOrEmpty(deviceSecret))
            {
                var (pid, psec) = ProjectSecretStore.TryLoad(deviceSecret);
                projectId = pid;
                projectSecret = psec;
            }
            if (Connected) status = "Connected and ready.";
        }

        private bool SignedIn => !string.IsNullOrEmpty(sessionJwt);
        private bool DeviceReady => !string.IsNullOrEmpty(deviceSecret) && !string.IsNullOrEmpty(deviceId);
        private bool ProjectReady => !string.IsNullOrEmpty(projectSecret) && !string.IsNullOrEmpty(projectId);
        private bool Connected => SignedIn && DeviceReady && ProjectReady;

        private void OnGUI()
        {
            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("AvatarGuard", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(
                "Protect your avatar's mesh before you upload it to VRChat.",
                EditorStyles.wordWrappedLabel);
            EditorGUILayout.Space(8);

            // Status rows.
            DrawRow("Signed in", SignedIn ? sessionEmail : "no", SignedIn);
            DrawRow("This computer", DeviceReady ? "ready" : "not set up", DeviceReady);
            DrawRow("This project", ProjectReady ? "ready" : "not set up", ProjectReady);

            EditorGUILayout.Space(10);

            if (!string.IsNullOrEmpty(pendingVerificationUrl))
            {
                EditorGUILayout.HelpBox(
                    "Your browser is opening so you can confirm it's you. Enter this code if asked:\n\n    " +
                    pendingUserCode + "\n\nLeave this window open; it finishes on its own.",
                    MessageType.Info);
                if (GUILayout.Button("Open the sign-in page again"))
                    Application.OpenURL(pendingVerificationUrl);
                EditorGUILayout.Space(6);
            }

            using (new EditorGUI.DisabledScope(busy))
            {
                if (!Connected)
                {
                    if (GUILayout.Button("Connect", GUILayout.Height(40)))
                        _ = Connect();
                    EditorGUILayout.LabelField(
                        "One tap. We email you a sign-in link and set the rest up for you.",
                        EditorStyles.centeredGreyMiniLabel);
                }
                else
                {
                    EditorGUILayout.HelpBox(
                        "You're ready. Select your avatar, then use\nTools > AvatarGuard > Protect Selected Avatar.",
                        MessageType.Info);
                }
            }

            EditorGUILayout.Space(8);
            EditorGUILayout.LabelField("Status", status, EditorStyles.wordWrappedMiniLabel);

            // Advanced / sign-out, tucked away.
            EditorGUILayout.Space(10);
            showAdvanced = EditorGUILayout.Foldout(showAdvanced, "Advanced");
            if (showAdvanced)
            {
                EditorGUI.indentLevel++;
                EditorGUI.BeginChangeCheck();
                apiUrl = EditorGUILayout.TextField("Server URL", apiUrl);
                if (EditorGUI.EndChangeCheck()) Settings.ApiBaseUrl = apiUrl;
                using (new EditorGUI.DisabledScope(busy || !SignedIn))
                {
                    if (GUILayout.Button("Sign out / disconnect this computer"))
                        SignOut();
                }
                EditorGUI.indentLevel--;
            }
        }

        private static void DrawRow(string label, string value, bool ok)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField((ok ? "\u2713 " : "\u2022 ") + label, GUILayout.Width(150));
                EditorGUILayout.LabelField(value, EditorStyles.miniLabel);
            }
        }

        private ApiClient MakeApi() => new ApiClient(apiUrl)
        {
            SessionJwt = sessionJwt,
            DeviceSecret = deviceSecret,
            ProjectSecret = projectSecret,
        };

        /// <summary>Sign in (if needed), set up this computer (if needed), set up this project (if needed).</summary>
        private async Task Connect()
        {
            busy = true;
            try
            {
                if (!SignedIn) await DoSignIn();
                if (SignedIn && !DeviceReady) await DoEnrollDevice();
                if (DeviceReady && !ProjectReady) await DoEnrollProject();
                status = Connected
                    ? "Connected. Select your avatar, then Tools > AvatarGuard > Protect Selected Avatar."
                    : "Something didn't finish. Try Connect again.";
            }
            catch (System.Exception ex)
            {
                status = "Couldn't connect: " + ex.Message;
                Debug.LogException(ex);
            }
            finally
            {
                busy = false;
                pendingUserCode = null;
                pendingVerificationUrl = null;
                Repaint();
            }
        }

        private async Task DoSignIn()
        {
            status = "Opening your browser to sign in...";
            Repaint();
            var api = new ApiClient(apiUrl);
            var start = await AuthService.StartDeviceLogin(api);
            pendingUserCode = start.userCode;
            pendingVerificationUrl = start.verificationUriComplete ?? start.verificationUri;
            if (!string.IsNullOrEmpty(pendingVerificationUrl)) Application.OpenURL(pendingVerificationUrl);
            status = "Waiting for you to confirm in your browser...";
            Repaint();

            var result = await AuthService.PollDeviceLogin(api, start.deviceCode, start.interval);
            sessionJwt = result.token;
            sessionEmail = result.user.email;
            CredentialStore.Store("session", sessionJwt);
            Settings.LastEmail = sessionEmail;
            pendingUserCode = null;
            pendingVerificationUrl = null;
            status = "Signed in as " + sessionEmail + ". Setting up...";
            Repaint();
        }

        private async Task DoEnrollDevice()
        {
            status = "Setting up this computer...";
            Repaint();
            var api = MakeApi();
            string label = UnityEngine.SystemInfo.deviceName + " / Unity " + Application.unityVersion;
            var enroll = await DeviceService.StartEnrollment(api, label);
            deviceSecret = enroll.deviceSecret;
            deviceId = enroll.deviceId;
            CredentialStore.Store("device", deviceSecret);
            CredentialStore.Store("deviceId", deviceId);
            // Devices activate immediately now; poll briefly only as a safety net.
            if (enroll.status != "active") await WaitActive(async () => (await DeviceService.PollStatus(api, deviceId)).status);
        }

        private async Task DoEnrollProject()
        {
            status = "Setting up this project...";
            Repaint();
            var api = MakeApi();
            string label = PlayerSettings.productName + " (" + PlayerSettings.productGUID.ToString().Substring(0, 8) + ")";
            // Project fingerprint: a hash of the Unity project's own GUID only. No file paths,
            // no machine info. Lets the dashboard list this project; identifies nothing else.
            using var h = System.Security.Cryptography.SHA256.Create();
            byte[] digest = h.ComputeHash(System.Text.Encoding.UTF8.GetBytes(PlayerSettings.productGUID.ToString()));
            var sb = new System.Text.StringBuilder();
            foreach (byte b in digest) sb.Append(b.ToString("x2"));

            var enroll = await ProjectService.StartEnrollment(api, label, sb.ToString(), deviceSecret);
            projectId = enroll.projectId;
            projectSecret = enroll.projectSecret;
            ProjectSecretStore.Store(deviceSecret, projectSecret, projectId);
            if (enroll.status != "active") await WaitActive(async () => (await ProjectService.PollStatus(api, projectId)).status);
        }

        private static async Task WaitActive(System.Func<Task<string>> poll)
        {
            for (int i = 0; i < 20; i++)
            {
                await Task.Delay(1500);
                var s = await poll();
                if (s == "active") return;
                if (s == "disabled") throw new System.Exception("disabled before it finished");
            }
            throw new System.Exception("timed out waiting for activation");
        }

        private void SignOut()
        {
            CredentialStore.Delete("session");
            CredentialStore.Delete("device");
            CredentialStore.Delete("deviceId");
            ProjectSecretStore.Delete();
            sessionJwt = sessionEmail = deviceSecret = deviceId = projectSecret = projectId = null;
            status = "Disconnected.";
            Repaint();
        }
    }
}
