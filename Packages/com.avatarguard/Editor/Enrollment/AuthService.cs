using System.Collections.Generic;
using System.Threading.Tasks;
using AvatarGuard.Editor.Api;
using UnityEngine;

namespace AvatarGuard.Editor.Enrollment
{
    /// <summary>
    /// Device-code login (same pattern as `gh auth login`). The plugin posts
    /// to /auth/device/start, shows the user a short code + URL, polls until
    /// the user activates in their browser.
    /// </summary>
    public static class AuthService
    {
        [System.Serializable]
        public class DeviceStartResponse
        {
            public string deviceCode;
            public string userCode;
            public int expiresIn;
            public string verificationUri;
            public string verificationUriComplete;
            public int interval;
        }

        [System.Serializable]
        public class DevicePollResponse
        {
            public string status; // "pending" | "expired" | "ok"
            public string token;
            public UserInfo user;
        }

        [System.Serializable]
        public class UserInfo { public string id; public string email; public bool isAdmin; }

        [System.Serializable]
        private class DevicePollBody { public string deviceCode; }

        [System.Serializable] private class EmptyReq { }

        public static async Task<DeviceStartResponse> StartDeviceLogin(ApiClient api)
        {
            var resp = await api.PostJson<EmptyReq, DeviceStartResponse>("/auth/device/start", new EmptyReq());
            if (!resp.Ok) throw new System.Exception("device/start: " + resp.Error);
            return resp.Body;
        }

        /// <summary>Poll until the user activates the login in their browser. Blocks.</summary>
        public static async Task<DevicePollResponse> PollDeviceLogin(ApiClient api, string deviceCode, int intervalSec)
        {
            while (true)
            {
                await Task.Delay(intervalSec * 1000);
                var resp = await api.PostJson<DevicePollBody, DevicePollResponse>(
                    "/auth/device/poll", new DevicePollBody { deviceCode = deviceCode });
                if (!resp.Ok) throw new System.Exception("device/poll: " + resp.Error);
                if (resp.Body.status == "ok") return resp.Body;
                if (resp.Body.status == "expired")
                    throw new System.Exception("device code expired, start over");
                // status == "pending" -> keep looping
            }
        }
    }
}
