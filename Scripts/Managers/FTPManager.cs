using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

public class FTPManager : MonoBehaviour
{
    [Space, Header("Upload Start Event"), SerializeField]
    UnityEvent UploadStartEvent;
    [Space, Header("Upload Complete Event"), SerializeField]
    UnityEvent UploadCompleteEvent;
    [Space, Header("Upload Error Event"), SerializeField]
    UnityEvent UploadErrorEvent;

    [Space, Header("Upload Progress Text"), SerializeField]
    List<Text> UploadProgress;

    [Space, Header("FTP Host"), SerializeField]
    string FTPHost = "ftp://cmi-e.com.tw/public_html/";
    [Space, Header("FTP User Name"), SerializeField]
    string FTPUserName = "cmiecomt";
    [Space, Header("FTP Password"), SerializeField]
    string FTPPassword = "cmie27252555";

    [Space, Header("Project Name"), SerializeField]
    public string strProjectName;
    [Space, Header("Interactive Name"), SerializeField]
    public string strInteractiveName;

    [Space, Header("Max Concurrent"), SerializeField]
    [Range(1, 2)] int iMaxConcurrent = 1;
    [Space, Header("Max Retries"), SerializeField]
    [Range(0, 5)] int iMaxRetries = 2;

    [Space, Header("Connect Timeout Ms"), SerializeField]
    int iConnectTimeoutMs = 30000;
    [Space, Header("Read Write Timeout Ms"), SerializeField]
    int iReadWriteTimeoutMs = 60000;

    // 取消所有上傳
    CancellationTokenSource _cts;
    // 有界並發
    SemaphoreSlim _gate;
    // 主緒 dispatcher
    readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();

    void Awake()
    {
        _cts = new CancellationTokenSource();
        _gate = new SemaphoreSlim(iMaxConcurrent, iMaxConcurrent);
        // 降低全域 ServicePointManager 的連線限制（避免爆連線）
        ServicePointManager.DefaultConnectionLimit = Math.Max(ServicePointManager.DefaultConnectionLimit, iMaxConcurrent);
    }

    void Update()
    {
        // 執行排到主緒的 UI 更新
        while (_mainThreadQueue.TryDequeue(out var action))
        {
            try { action?.Invoke(); } catch (Exception ex) { Debug.LogException(ex); }
        }
    }

    void OnDestroy()
    {
        try { _cts.Cancel(); } catch { }
        _gate?.Dispose();
        _cts?.Dispose();
    }

    class Job { public string fileName; public byte[] data; }

    /// <summary>
    /// 丟檔案進「Task 佇列」。它會在背景排隊上傳，並受 SemaphoreSlim 限流。
    /// </summary>
    public void UploadFile(string fileName, byte[] fileContents)
    {
        // fire-and-forget；錯誤會透過事件與 log 告知
        _ = UploadWrapperAsync(new Job { fileName = fileName, data = fileContents }, _cts.Token);
    }

    async Task UploadWrapperAsync(Job job, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await UploadFileAsync(job.fileName, job.data, p =>
            {
                // 回主緒更新 UI
                PostToMainThread(() =>
                {
                    foreach (var t in UploadProgress) if (t != null) t.text = $"{p * 100f:F2}%";
                });
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    void PostToMainThread(Action a) => _mainThreadQueue.Enqueue(a);

    async Task UploadFileAsync(string fileName, byte[] fileContents, Action<float> onProgress, CancellationToken ct)
    {
        PostToMainThread(() => UploadStartEvent?.Invoke());

        // 先確保目錄存在（逐層 MakeDirectory）
        try
        {
            var basePath = $"{FTPHost}/{strProjectName}";
            await EnsureFoldersExistAsync(basePath, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"EnsureFoldersExist 失敗：{ex.Message}");
            // 仍嘗試上傳一次，某些伺服器會自動建立
        }

        int attempt = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            attempt++;

            try
            {
                var uri = new Uri($"{FTPHost}/{strProjectName}/{fileName}");
                Debug.Log("Path: " + uri);

                var request = (FtpWebRequest)WebRequest.Create(uri);
                request.Method = WebRequestMethods.Ftp.UploadFile;
                request.Credentials = new NetworkCredential(FTPUserName, FTPPassword);

                // 穩健參數
                request.UseBinary = true;
                request.UsePassive = true;     // 穿防火牆較穩
                request.KeepAlive = false;     // 每檔獨立連線
                request.Proxy = null;
                request.Timeout = iConnectTimeoutMs;
                request.ReadWriteTimeout = iReadWriteTimeoutMs;
                request.ContentLength = fileContents.Length;

                try { request.ServicePoint.ConnectionLimit = Math.Max(request.ServicePoint.ConnectionLimit, iMaxConcurrent); }
                catch { /* 某些平台不支援，忽略 */ }

                // 寫入資料
                using (var reqStream = await request.GetRequestStreamAsync().ConfigureAwait(false))
                {
                    int sent = 0;
                    int total = fileContents.Length;
                    var buffer = new byte[8192];

                    using (var ms = new MemoryStream(fileContents))
                    {
                        int read;
                        while ((read = await ms.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                        {
                            await reqStream.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                            sent += read;
                            onProgress?.Invoke((float)sent / total);
                        }
                    }
                }

                // 讀取回應
                using (var resp = (FtpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                {
                    Debug.Log($"Upload Complete, status {resp.StatusDescription}");
                }

                PostToMainThread(() => UploadCompleteEvent?.Invoke());
                return; // 成功
            }
            catch (WebException wex) when (IsTransient(wex) && attempt <= iMaxRetries)
            {
                // 暫時性錯誤，指數退避
                int delayMs = (int)Mathf.Pow(2, attempt - 1) * 1000; // 1s,2s,4s...
                Debug.LogWarning($"上傳失敗（第 {attempt} 次，重試於 {delayMs}ms）：{wex.Status} {wex.Message}");
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                continue;
            }
            catch (OperationCanceledException)
            {
                Debug.LogWarning("上傳已被取消");
                PostToMainThread(() => UploadErrorEvent?.Invoke());
                throw;
            }
            catch (Exception ex)
            {
                Debug.LogError($"Error uploading file：{ex.Message}");
                PostToMainThread(() => UploadErrorEvent?.Invoke());
                return; // 結束（失敗）
            }
        }
    }

    bool IsTransient(WebException wex)
    {
        return wex.Status == WebExceptionStatus.ConnectFailure
            || wex.Status == WebExceptionStatus.Timeout
            || wex.Status == WebExceptionStatus.ReceiveFailure
            || wex.Status == WebExceptionStatus.SendFailure
            || wex.Status == WebExceptionStatus.NameResolutionFailure
            || wex.Status == WebExceptionStatus.ProxyNameResolutionFailure
            || wex.Status == WebExceptionStatus.ConnectionClosed;
    }

    async Task EnsureFoldersExistAsync(string basePath, CancellationToken ct)
    {
        var baseUri = new Uri(basePath.EndsWith("/") ? basePath : basePath + "/");
        var parts = baseUri.AbsolutePath.Trim('/').Split('/');
        if (parts.Length == 0) return;

        string cumulative = "";
        for (int i = 0; i < parts.Length; i++)
        {
            ct.ThrowIfCancellationRequested();

            cumulative += "/" + parts[i];
            var makeDirUri = new Uri($"{baseUri.Scheme}://{baseUri.Host}{cumulative}");
            var mk = (FtpWebRequest)WebRequest.Create(makeDirUri);
            mk.Method = WebRequestMethods.Ftp.MakeDirectory;
            mk.Credentials = new NetworkCredential(FTPUserName, FTPPassword);
            mk.UsePassive = true; mk.UseBinary = true; mk.KeepAlive = false; mk.Proxy = null;
            mk.Timeout = iConnectTimeoutMs; mk.ReadWriteTimeout = iReadWriteTimeoutMs;

            try
            {
                using var _ = (FtpWebResponse)await mk.GetResponseAsync().ConfigureAwait(false);
            }
            catch (WebException wex)
            {
                // 550 代表已存在，忽略；其他錯誤才拋出
                if (wex.Response is FtpWebResponse r &&
                    r.StatusCode == FtpStatusCode.ActionNotTakenFileUnavailable)
                {
                    continue;
                }
                throw;
            }
        }
    }

    // ======= 公用控制 =======

    /// <summary>
    /// 取消所有尚未完成的上傳（可在場景切換或離開時呼叫）
    /// </summary>
    public void CancelAll()
    {
        try { _cts.Cancel(); } catch { }
    }
}