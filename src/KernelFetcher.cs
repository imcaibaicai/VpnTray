using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace VpnTray
{
    internal sealed class KernelFetchResult
    {
        public bool Ok;
        public string Message = "";
        public string AssetName = "";
        public bool UsedFallback;
    }

    /// <summary>
    /// 从上游 Release 拉内核（逻辑对照仓库里的 fetch-kernel.ps1）：
    /// GitHub API 找名字同时含 windows/x64 且以 .exe 结尾的资产 → 下载到程序目录 → 校验非空。
    /// 失败时依次回退：本地 fetch-kernel.ps1 → 浏览器打开 Release 页面。
    /// </summary>
    internal static class KernelFetcher
    {
        public const string Repo = "Yan233th/SHIEP-Pipeline";
        public const string ApiLatest = "https://api.github.com/repos/Yan233th/SHIEP-Pipeline/releases/latest";
        public const string ReleasesPage = "https://github.com/Yan233th/SHIEP-Pipeline/releases";
        public const string UserAgent = "vpn-tray-fetch";

        private static readonly Regex UrlRx = new Regex("\"browser_download_url\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.Compiled);
        private static readonly Regex NameRx = new Regex("\"name\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.Compiled);

        public static KernelFetchResult Run(Action<string, LogKind> log)
        {
            KernelFetchResult r = new KernelFetchResult();
            string appDir = "";
            try { appDir = AppSettings.AppDir; } catch { }
            if (string.IsNullOrEmpty(appDir))
            {
                r.Message = "拿不到程序目录，无法保存内核";
                return r;
            }

            string target = Path.Combine(appDir, KernelLocator.ExeName);

            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
            catch { }

            if (log != null) log("[GUI] 正在查询上游 Release：" + Repo, LogKind.Info);

            string json = null;
            try { json = GetText(ApiLatest); }
            catch (Exception ex)
            {
                r.Message = "查询 Release 失败：" + ex.Message;
                if (log != null) log("[GUI] " + r.Message, LogKind.Err);
            }

            string url = null;
            string assetName = "";
            string assets = "";
            if (!string.IsNullOrEmpty(json))
            {
                foreach (string u in Matches(UrlRx, json))
                {
                    string fileName = LastSegment(u);
                    if (assets.Length < 180) assets += fileName + " ";
                    if (IsWindowsX64Exe(fileName))
                    {
                        url = u;
                        assetName = fileName;
                        break;
                    }
                }
                if (url == null && assets.Length == 0)
                {
                    // 资产列表读不到时，退一步用 "name" 字段给出可读的原因
                    foreach (string n in Matches(NameRx, json))
                    {
                        if (assets.Length >= 180) break;
                        assets += n + " ";
                    }
                }
            }

            if (!string.IsNullOrEmpty(url))
            {
                try
                {
                    if (log != null) log("[GUI] 开始下载 " + assetName + " → " + target, LogKind.Info);
                    DownloadTo(url, target);
                    long len = 0;
                    try { len = new FileInfo(target).Length; } catch { }
                    if (len > 0)
                    {
                        r.Ok = true;
                        r.AssetName = assetName;
                        r.Message = "内核已下载：" + target + "（" + len.ToString("N0") + " 字节）";
                        if (log != null) log("[GUI] " + r.Message, LogKind.Info);
                        return r;
                    }
                    try { File.Delete(target); } catch { }
                    r.Message = "下载到的文件是空的，已删掉重来";
                    if (log != null) log("[GUI] " + r.Message, LogKind.Err);
                }
                catch (Exception ex)
                {
                    r.Message = "下载内核失败：" + ex.Message;
                    if (log != null) log("[GUI] " + r.Message, LogKind.Err);
                }
            }
            else if (string.IsNullOrEmpty(r.Message))
            {
                r.Message = "上游没有 windows-x64 的 exe 资产" +
                    (assets.Length > 0 ? "（现有：" + assets.Trim() + "）" : "");
                if (log != null) log("[GUI] " + r.Message, LogKind.Err);
            }

            // 回退 1：程序目录里的 fetch-kernel.ps1
            string script = Path.Combine(appDir, KernelLocator.ScriptName);
            try
            {
                if (File.Exists(script))
                {
                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = "powershell.exe";
                    psi.Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\"";
                    psi.WorkingDirectory = appDir;
                    psi.UseShellExecute = true;
                    Process.Start(psi);
                    r.UsedFallback = true;
                    r.Message = "已改用程序目录里的 fetch-kernel.ps1 拉取内核，等它跑完再点「连接」";
                    if (log != null) log("[GUI] " + r.Message, LogKind.Warn);
                    return r;
                }
            }
            catch (Exception ex)
            {
                if (log != null) log("[GUI] 启动 fetch-kernel.ps1 失败：" + ex.Message, LogKind.Err);
            }

            // 回退 2：浏览器打开 Release 页面，让人手工下
            try
            {
                ProcessStartInfo psi2 = new ProcessStartInfo();
                psi2.FileName = ReleasesPage;
                psi2.UseShellExecute = true;
                Process.Start(psi2);
                r.UsedFallback = true;
                r.Message = "已在浏览器里打开内核下载页，下好后放到：" + target;
                if (log != null) log("[GUI] " + r.Message, LogKind.Warn);
            }
            catch (Exception ex)
            {
                if (log != null) log("[GUI] 打开下载页也失败了：" + ex.Message, LogKind.Err);
            }
            return r;
        }

        private static bool IsWindowsX64Exe(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
            string l = name.ToLowerInvariant();
            return l.IndexOf("windows") >= 0 && l.IndexOf("x64") >= 0;
        }

        private static string LastSegment(string url)
        {
            int i = url.LastIndexOf('/');
            return i >= 0 && i + 1 < url.Length ? url.Substring(i + 1) : url;
        }

        private static string[] Matches(Regex rx, string text)
        {
            List<string> list = new List<string>();
            foreach (Match m in rx.Matches(text))
            {
                if (m.Groups.Count > 1) list.Add(m.Groups[1].Value);
            }
            return list.ToArray();
        }

        private static string GetText(string url)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = UserAgent;
            req.Accept = "application/vnd.github+json";
            req.Timeout = 20000;
            req.ReadWriteTimeout = 30000;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream s = resp.GetResponseStream())
            using (StreamReader sr = new StreamReader(s, Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        private static void DownloadTo(string url, string dest)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = UserAgent;
            req.Timeout = 30000;
            req.ReadWriteTimeout = 120000;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream s = resp.GetResponseStream())
            using (FileStream fs = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buf = new byte[65536];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0) fs.Write(buf, 0, n);
                fs.Flush();
            }
        }
    }
}
