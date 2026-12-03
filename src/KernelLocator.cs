using System;
using System.IO;

namespace VpnTray
{
    /// <summary>内核是怎么被找到的。显式配置之外命中时，日志补一行"已定位"，方便排查搬家问题。</summary>
    internal enum KernelSource
    {
        None = 0,
        Explicit,      // 设置里写死、且文件确实存在
        AppDir,        // 程序目录
        AppSubdir,     // 程序目录下的 kernel / bin / core / dist
        ParentDir,     // 上两级目录（用户把 exe 单独拖出来的情形）
        DataDir,       // 数据目录（%APPDATA%\VpnTray 及它的 kernel 子目录）
        PathEnv        // 系统 PATH 里
    }

    internal sealed class KernelResolution
    {
        public string Path { get; private set; }
        public KernelSource Source { get; private set; }
        public bool Found { get { return !string.IsNullOrEmpty(Path); } }

        /// <summary>来自设置里的显式配置：这种情况不必再刷一行"已定位"。</summary>
        public bool Explicit { get { return Source == KernelSource.Explicit; } }

        public KernelResolution(string path, KernelSource source)
        {
            Path = path;
            Source = source;
        }

        public static KernelResolution Missing()
        {
            return new KernelResolution("", KernelSource.None);
        }

        /// <summary>来源的中文说法，进日志用。</summary>
        public string SourceText
        {
            get
            {
                switch (Source)
                {
                    case KernelSource.Explicit: return "设置里指定";
                    case KernelSource.AppDir: return "程序目录";
                    case KernelSource.AppSubdir: return "程序目录的子目录";
                    case KernelSource.ParentDir: return "上级目录";
                    case KernelSource.DataDir: return "数据目录";
                    case KernelSource.PathEnv: return "系统 PATH";
                    default: return "未找到";
                }
            }
        }
    }

    /// <summary>
    /// 内核定位：设置里的路径 → 程序目录 → 程序目录子目录 → 上级目录 → 数据目录 → PATH。
    /// 每一跳都要求文件真的存在，旧 ini 里的失效绝对路径不会成为唯一答案。
    /// </summary>
    internal static class KernelLocator
    {
        public const string ExeName = "pipeline.exe";
        public const string ScriptName = "fetch-kernel.ps1";

        private static readonly string[] SubDirs = new string[] { "kernel", "bin", "core", "dist" };

        public static KernelResolution Resolve(AppSettings s)
        {
            return Resolve(s, AppSettings.AppDir);
        }

        /// <summary>appDir 可显式给出：自检用它模拟"程序目录里没有内核"，正常流程走 Resolve(s)。</summary>
        public static KernelResolution Resolve(AppSettings s, string appDir)
        {
            // 1) 设置里写死的路径：必须同时确认文件存在（换机器/搬家后旧绝对路径必然失效）
            if (s != null && !string.IsNullOrEmpty(s.PipelinePath) && Exists(s.PipelinePath))
                return new KernelResolution(Full(s.PipelinePath), KernelSource.Explicit);

            if (!string.IsNullOrEmpty(appDir))
            {
                // 2) 程序目录
                string direct = Combine(appDir, ExeName);
                if (Exists(direct)) return new KernelResolution(Full(direct), KernelSource.AppDir);

                // 3) 程序目录的子目录（发布包/解压目录的常见摆法）
                foreach (string sub in SubDirs)
                {
                    string p = Combine(Combine(appDir, sub), ExeName);
                    if (Exists(p)) return new KernelResolution(Full(p), KernelSource.AppSubdir);
                }

                // 4) 向上两级：把 exe 从整包目录里拖出来单独放，或把目录又套了一层
                try
                {
                    DirectoryInfo d = new DirectoryInfo(appDir);
                    for (int i = 0; i < 2 && d != null && d.Parent != null; i++)
                    {
                        d = d.Parent;
                        string p = Combine(d.FullName, ExeName);
                        if (Exists(p)) return new KernelResolution(Full(p), KernelSource.ParentDir);
                    }
                }
                catch { }
            }

            // 5) 数据目录（%APPDATA%\VpnTray 与它的 kernel 子目录）
            try
            {
                string dataDir = AppSettings.DataDir;
                string p1 = Combine(dataDir, ExeName);
                if (Exists(p1)) return new KernelResolution(Full(p1), KernelSource.DataDir);
                string p2 = Combine(Combine(dataDir, "kernel"), ExeName);
                if (Exists(p2)) return new KernelResolution(Full(p2), KernelSource.DataDir);
            }
            catch { }

            // 6) %PATH%：手动切分遍历，不走 ShellExecute（不弹窗、能给出确定结论）
            try
            {
                string pathVar = Environment.GetEnvironmentVariable("PATH");
                if (!string.IsNullOrEmpty(pathVar))
                {
                    string[] parts = pathVar.Split(';');
                    foreach (string raw in parts)
                    {
                        if (raw == null) continue;
                        string dir = raw.Trim().Trim('"');
                        if (dir.Length == 0 || !Directory.Exists(dir)) continue;
                        string p = Combine(dir, ExeName);
                        if (Exists(p)) return new KernelResolution(Full(p), KernelSource.PathEnv);
                    }
                }
            }
            catch { }

            return KernelResolution.Missing();
        }

        /// <summary>缺内核时的中文指引（不含 [GUI] 前缀，由调用方补）。</summary>
        public static string[] Guidance(AppSettings s)
        {
            string appDir = AppSettings.AppDir;
            string script = Combine(appDir, ScriptName);
            string[] lines = new string[]
            {
                "没找到内核程序 pipeline.exe，连接无法继续（这是配置问题，不是网络问题）。",
                "任选一条出路：",
                "① 点「设置」→「高级」页右边的「下载内核」按钮，程序会自动从 GitHub 取最新的 Windows x64 版；",
                "② 在程序目录运行 fetch-kernel.ps1：" + script + "，命令 powershell -NoProfile -ExecutionPolicy Bypass -File \"" + script + "\"；",
                "③ 点「设置」→「高级」→ 内核路径「浏览」，把已有的 pipeline.exe 指给它。"
            };
            return lines;
        }

        private static bool Exists(string path)
        {
            try { return !string.IsNullOrEmpty(path) && File.Exists(path); }
            catch { return false; }
        }

        private static string Combine(string a, string b)
        {
            try
            {
                if (string.IsNullOrEmpty(a)) return b;
                return System.IO.Path.Combine(a, b);
            }
            catch { return ""; }
        }

        private static string Full(string path)
        {
            try { return System.IO.Path.GetFullPath(path); }
            catch { return path; }
        }
    }
}
