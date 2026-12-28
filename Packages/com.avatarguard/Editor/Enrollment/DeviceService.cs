using System.Threading.Tasks;
using AvatarGuard.Editor.Api;

namespace AvatarGuard.Editor.Enrollment
{
    public static class DeviceService
    {
        [System.Serializable]
        public class EnrollRequest { public string label; public string hardwareFingerprintHash; }

        [System.Serializable]
        public class EnrollResponse { public string deviceId; public string deviceSecret; public string status; }

        [System.Serializable]
        public class StatusResponse
        {
            public string id;
            public string label;
            public string status; // "pending" | "active" | "disabled"
        }

        public static async Task<EnrollResponse> StartEnrollment(ApiClient api, string label)
        {
            var body = new EnrollRequest
            {
                label = label,
                hardwareFingerprintHash = Settings.InstallId(),
            };
            var resp = await api.PostJson<EnrollRequest, EnrollResponse>("/devices/enroll", body);
            if (!resp.Ok) throw new System.Exception("device enroll: " + resp.Error);
            return resp.Body;
        }

        public static async Task<StatusResponse> PollStatus(ApiClient api, string deviceId)
        {
            var resp = await api.GetJson<StatusResponse>("/devices/" + deviceId + "/status");
            if (!resp.Ok) throw new System.Exception("device status: " + resp.Error);
            return resp.Body;
        }
    }

    public static class ProjectService
    {
        [System.Serializable]
        public class EnrollRequest
        {
            public string label;
            public string projectFingerprintHash;
            public string deviceSecret;
        }

        [System.Serializable]
        public class EnrollResponse
        {
            public string projectId;
            public string projectSecret;
            public string deviceId;
            public string status;
        }

        [System.Serializable]
        public class StatusResponse
        {
            public string id;
            public string status;
            public string label;
        }

        public static async Task<EnrollResponse> StartEnrollment(
            ApiClient api, string label, string projectFingerprint, string deviceSecret)
        {
            var body = new EnrollRequest
            {
                label = label,
                projectFingerprintHash = projectFingerprint,
                deviceSecret = deviceSecret,
            };
            var resp = await api.PostJson<EnrollRequest, EnrollResponse>("/projects/enroll", body);
            if (!resp.Ok) throw new System.Exception("project enroll: " + resp.Error);
            return resp.Body;
        }

        public static async Task<StatusResponse> PollStatus(ApiClient api, string projectId)
        {
            var resp = await api.GetJson<StatusResponse>("/projects/" + projectId + "/status");
            if (!resp.Ok) throw new System.Exception("project status: " + resp.Error);
            return resp.Body;
        }
    }
}
