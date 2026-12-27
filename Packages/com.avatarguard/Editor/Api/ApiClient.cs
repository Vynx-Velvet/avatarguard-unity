using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace AvatarGuard.Editor.Api
{
    /// <summary>
    /// Thin HTTPS client against the AvatarGuard backend.
    /// Nothing sensitive lives here: it's a courier. Secrets are injected by
    /// the caller via WithSession / WithDeviceProject helpers.
    /// </summary>
    public class ApiClient
    {
        public string BaseUrl { get; private set; }
        public string SessionJwt { get; set; }
        public string DeviceSecret { get; set; }
        public string ProjectSecret { get; set; }

        public ApiClient(string baseUrl)
        {
            if (string.IsNullOrEmpty(baseUrl)) throw new ArgumentException("baseUrl required");
            BaseUrl = baseUrl.TrimEnd('/');
        }

        // --- Request helpers ------------------------------------------------

        public async Task<HttpResponse<TResp>> PostJson<TReq, TResp>(string path, TReq body,
            Dictionary<string, string> extraHeaders = null)
        {
            using var req = new UnityWebRequest(BaseUrl + path, UnityWebRequest.kHttpVerbPOST);
            byte[] json = Encoding.UTF8.GetBytes(JsonUtility.ToJson(body));
            req.uploadHandler = new UploadHandlerRaw(json);
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            req.SetRequestHeader("Accept", "application/json");
            ApplyAuth(req, extraHeaders);
            return await Send<TResp>(req);
        }

        public async Task<HttpResponse<TResp>> GetJson<TResp>(string path,
            Dictionary<string, string> extraHeaders = null)
        {
            using var req = new UnityWebRequest(BaseUrl + path, UnityWebRequest.kHttpVerbGET);
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Accept", "application/json");
            ApplyAuth(req, extraHeaders);
            return await Send<TResp>(req);
        }

        /// <summary>POST raw bytes with custom headers. Used for /protect.</summary>
        public async Task<HttpResponse<TResp>> PostOctet<TResp>(string path, byte[] body,
            Dictionary<string, string> extraHeaders)
        {
            using var req = new UnityWebRequest(BaseUrl + path, UnityWebRequest.kHttpVerbPOST);
            req.uploadHandler = new UploadHandlerRaw(body);
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/octet-stream");
            req.SetRequestHeader("Accept", "application/json");
            ApplyAuth(req, extraHeaders);
            return await Send<TResp>(req);
        }

        private void ApplyAuth(UnityWebRequest req, Dictionary<string, string> extra)
        {
            if (!string.IsNullOrEmpty(SessionJwt))
                req.SetRequestHeader("Authorization", "Bearer " + SessionJwt);
            if (!string.IsNullOrEmpty(DeviceSecret))
                req.SetRequestHeader("X-AG-DeviceSecret", DeviceSecret);
            if (!string.IsNullOrEmpty(ProjectSecret))
                req.SetRequestHeader("X-AG-ProjectSecret", ProjectSecret);
            if (extra != null)
            {
                foreach (var kv in extra)
                    req.SetRequestHeader(kv.Key, kv.Value);
            }
        }

        private async Task<HttpResponse<T>> Send<T>(UnityWebRequest req)
        {
            var op = req.SendWebRequest();
            while (!op.isDone) await Task.Yield();

            var resp = new HttpResponse<T>
            {
                Status = (int)req.responseCode,
                RawBody = req.downloadHandler != null ? req.downloadHandler.text : "",
            };
            if (req.result == UnityWebRequest.Result.ConnectionError)
            {
                resp.Error = "connection error: " + req.error;
                return resp;
            }
            if (resp.Status >= 200 && resp.Status < 300)
            {
                try { resp.Body = JsonUtility.FromJson<T>(resp.RawBody); }
                catch (Exception ex) { resp.Error = "json parse: " + ex.Message; }
            }
            else
            {
                resp.Error = "http " + resp.Status + ": " + resp.RawBody;
            }
            return resp;
        }
    }

    public class HttpResponse<T>
    {
        public int Status;
        public string RawBody;
        public T Body;
        public string Error;
        public bool Ok => Status >= 200 && Status < 300 && string.IsNullOrEmpty(Error);
    }
}
