using System;
using System.IO;
using System.Text;
using System.Threading;

namespace Camerasample
{
    /// <summary>
    /// 文件日志（按天切分，自动清理过期文件）
    ///
    /// 为什么要写文件：
    ///   界面上只保留 200 条日志，程序一关就全没了。
    ///   产线出了问题（"这批货全是 NG"），事后要能翻回当时的记录。
    ///
    /// 文件位置：{程序目录}\Logs\2026-12-10.log
    /// 切分规则：按自然日切，每天一个文件
    /// 清理规则：超过 LogKeepDays 天的自动删除
    ///
    /// 线程安全：Write 可以从任意线程调用（内部加锁）
    /// </summary>
    public class FileLogger : IDisposable
    {
        // ===== 内部状态 =====

        /// <summary>写文件时的锁。多个线程同时写会交叉，必须串行化</summary>
        private readonly object _lock = new object();

        /// <summary>日志目录的完整路径</summary>
        private readonly string _dir;

        /// <summary>当前正在写的文件日期（用于判断是否跨天）</summary>
        private DateTime _currentDate = DateTime.MinValue;

        /// <summary>当前日志文件流</summary>
        private FileStream _stream;

        /// <summary>带缓存的写入器</summary>
        private StreamWriter _writer;

        /// <summary>保留天数，超过的日志在跨天时被清理</summary>
        private readonly int _keepDays;

        /// <summary>是否已释放</summary>
        private bool _disposed;

        // ===== 构造 =====

        /// <summary>
        /// 创建日志记录器
        /// </summary>
        /// <param name="dir">日志目录（相对路径会以程序目录为基准）</param>
        /// <param name="keepDays">保留天数，0 或负数表示永不清理</param>
        public FileLogger(string dir, int keepDays)
        {
            _dir = Path.IsPathRooted(dir)
                ? dir
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, dir);
            _keepDays = keepDays;

            try
            {
                Directory.CreateDirectory(_dir);
            }
            catch
            {
                // 目录建不出来（权限问题）时降级：不写文件，但不能崩
                _dir = null;
            }
        }

        // ===== 写入 =====

        /// <summary>
        /// 写一条日志
        /// </summary>
        /// <param name="level">级别标签，如 INFO / WARN / ERROR / OK</param>
        /// <param name="message">内容</param>
        public void Write(string level, string message)
        {
            if (_disposed || _dir == null) return;

            lock (_lock)
            {
                try
                {
                    EnsureTodayOpen();

                    if (_writer == null) return;

                    // 时间戳精确到毫秒，排障时有用
                    string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level,-5}] {message}";
                    _writer.WriteLine(line);

                    // ⚠ 每条都立即刷盘。
                    //   为什么不攒着批量写：
                    //   视觉程序一旦崩溃（相机断线、Halcon 异常、强杀进程），
                    //   缓冲区里没刷的日志全丢——而恰恰是崩溃前那几条最有用。
                    //   日志量很小（每秒几条），立即刷盘的开销可以忽略。
                    _writer.Flush();
                }
                catch
                {
                    // 日志写失败不能影响主流程
                }
            }
        }

        /// <summary>写信息级日志</summary>
        public void Info(string message) => Write("INFO", message);

        /// <summary>写成功级日志</summary>
        public void Ok(string message) => Write("OK", message);

        /// <summary>写警告级日志</summary>
        public void Warn(string message) => Write("WARN", message);

        /// <summary>写错误级日志</summary>
        public void Error(string message) => Write("ERROR", message);

        // ===== 打开今天的文件 =====

        /// <summary>
        /// 确保当前打开的是今天的日志文件。
        /// 跨天时自动关闭昨天的文件、打开新文件，并触发一次旧文件清理。
        /// </summary>
        private void EnsureTodayOpen()
        {
            DateTime today = DateTime.Today;
            if (_writer != null && _currentDate == today) return;

            CloseCurrent();

            string path = Path.Combine(_dir, $"{today:yyyy-MM-dd}.log");
            _stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _writer = new StreamWriter(_stream, new UTF8Encoding(false));
            _writer.AutoFlush = false;
            _currentDate = today;

            // 每次打开新文件时顺手清理过期日志（一天只做一次，开销可忽略）
            CleanupOld();
        }

        // ===== 清理过期 =====

        /// <summary>
        /// 删除超过保留天数的日志文件
        /// </summary>
        private void CleanupOld()
        {
            if (_keepDays <= 0 || _dir == null) return;

            try
            {
                DateTime limit = DateTime.Today.AddDays(-_keepDays);
                foreach (var f in Directory.GetFiles(_dir, "*.log"))
                {
                    try
                    {
                        if (File.GetLastWriteTime(f) < limit)
                            File.Delete(f);
                    }
                    catch { }
                }
            }
            catch { }
        }

        // ===== 关闭 =====

        /// <summary>关闭当前文件</summary>
        private void CloseCurrent()
        {
            try { _writer?.Flush(); } catch { }
            try { _writer?.Dispose(); } catch { }
            try { _stream?.Dispose(); } catch { }
            _writer = null;
            _stream = null;
        }

        /// <summary>释放资源（程序退出时调用）</summary>
        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                CloseCurrent();
            }
        }
    }
}