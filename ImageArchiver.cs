using System;
using System.IO;

namespace Camerasample
{
    /// <summary>
    /// 图像存档（NG 图 / 全图 可选）
    ///
    /// 为什么要存 NG 图：
    ///   客户反馈"这批全是 NG"，你必须能看到当时的图像才知道为什么。
    ///   没有图就只能猜，这是工业现场最常见、也最痛苦的问题。
    ///
    /// 文件命名：{序号}_{时间}_{结果}_{直径}.bmp
    ///   例：000123_20261210_203512_NG_2487.bmp
    ///   序号连续递增，方便对着日志逐条核对
    ///
    /// 目录结构：
    ///   Images\2026-12-10\NG\*.bmp
    ///   Images\2026-12-10\OK\*.bmp   （只有开启 SaveAllImages 才有）
    /// </summary>
    public class ImageArchiver
    {
        // ===== 配置 =====

        /// <summary>图像保存根目录（完整路径）</summary>
        private readonly string _root;

        /// <summary>是否保存 NG 图</summary>
        private readonly bool _saveNg;

        /// <summary>是否保存所有图（含 OK）</summary>
        private readonly bool _saveAll;

        /// <summary>保留天数，超过的日期目录会被清理；0 = 永不清理</summary>
        private readonly int _keepDays;

        /// <summary>当前已保存的张数（用于文件名序号）</summary>
        private long _counter;

        /// <summary>上次清理日期（每天只在第一次保存时清理一次）</summary>
        private DateTime _lastCleanupDate = DateTime.MinValue;

        /// <summary>上次保存失败时记的时间，避免每帧都尝试并刷屏</summary>
        private DateTime _lastErrorLog = DateTime.MinValue;

        // ===== 事件 =====

        /// <summary>需要报告日志时触发（参数：消息, 是否错误）</summary>
        public event Action<string, bool> OnLog;

        // ===== 构造 =====

        /// <summary>
        /// 创建存档器
        /// </summary>
        /// <param name="rootDir">根目录（相对路径以程序目录为基准）</param>
        /// <param name="saveNg">保存 NG 图</param>
        /// <param name="saveAll">保存全部图</param>
        /// <param name="keepDays">保留天数，0 = 永不清理</param>
        public ImageArchiver(string rootDir, bool saveNg, bool saveAll, int keepDays)
        {
            _root = Path.IsPathRooted(rootDir)
                ? rootDir
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, rootDir);
            _saveNg = saveNg;
            _saveAll = saveAll;
            _keepDays = keepDays;

            // ★ 启动时扫描已有文件，把计数器续上。
            //   否则程序一重启序号又从 1 开始，
            //   同一目录里会出现多个 000001_xxx，对着日志找图时会混乱。
            //   （文件名带时间戳不会真冲突，但序号本身失去了"唯一且递增"的意义）
            InitializeCounter();
        }

        /// <summary>
        /// 启动时续接的图像序号（0 表示目录为空、没有续接）。
        /// 外部可以在构造后读它并打日志——
        /// 因为构造期间 OnLog 还没被订阅，构造函数里发的事件会丢掉。
        /// </summary>
        public long InitialSequence { get; private set; }

        /// <summary>
        /// 扫描根目录下所有 bmp，取文件名前缀的最大序号，让本次运行接着往后编号。
        /// 目录不存在或扫描失败都静默忽略（从 0 开始也无所谓）。
        /// </summary>
        private void InitializeCounter()
        {
            try
            {
                if (!Directory.Exists(_root)) return;

                long max = 0;
                foreach (var f in Directory.EnumerateFiles(_root, "*.bmp", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileName(f);
                    int us = name.IndexOf('_');
                    if (us <= 0) continue;

                    // 文件名格式：{6位序号}_{yyyyMMdd}_{HHmmss}_{fff}_{结果}_{直径}_seq{N}.bmp
                    if (long.TryParse(name.Substring(0, us), out long n) && n > max)
                        max = n;
                }

                if (max > 0)
                {
                    _counter = max;
                    InitialSequence = max;
                }
            }
            catch { }
        }

        // ===== 保存 =====

        /// <summary>
        /// 按当前结果决定是否保存图像
        /// </summary>
        /// <param name="isOk">本次是否判定合格</param>
        /// <param name="diamMm">实测直径（用于文件名，-1 表示未找到）</param>
        /// <param name="seq">PLC 序列号</param>
        /// <param name="saveAction">真正执行保存的动作（由调用方提供，用 Halcon 的 write_image）</param>
        /// <returns>是否真的执行了保存</returns>
        public bool SaveIfNeeded(bool isOk, double diamMm, ushort seq, Action<string> saveAction)
        {
            // 判定是否需要存
            bool need = _saveAll || (!isOk && _saveNg);
            if (!need) return false;

            try
            {
                DateTime now = DateTime.Now;

                // 每天第一次保存时清理过期目录
                if (_keepDays > 0 && _lastCleanupDate != now.Date)
                {
                    CleanupOld(now);
                    _lastCleanupDate = now.Date;
                }

                string sub = isOk ? "OK" : "NG";
                string dir = Path.Combine(_root, $"{now:yyyy-MM-dd}", sub);
                Directory.CreateDirectory(dir);

                // 序号用 Interlocked.Increment 的【返回值】，
                // 不能用"先递增再读字段"：多线程下字段可能已被别的线程改掉，
                // 那样两张图会拿到同一个序号。
                long idx = System.Threading.Interlocked.Increment(ref _counter);

                // 文件名：序号_日期_时间_结果_直径mmx100_序列号.bmp
                string diamPart = diamMm > 0 ? ((int)Math.Round(diamMm * 100)).ToString() : "NA";
                string name = $"{idx:D6}_{now:yyyyMMdd_HHmmss_fff}_{sub}_{diamPart}_seq{seq}.bmp";
                string path = Path.Combine(dir, name);

                saveAction(path);

                OnLog?.Invoke($"图像已存档: {sub}\\{name}", false);
                return true;
            }
            catch (Exception ex)
            {
                // 存图失败不能影响生产，但也不能刷屏：每 10 秒最多报一次
                if ((DateTime.Now - _lastErrorLog).TotalSeconds > 10)
                {
                    _lastErrorLog = DateTime.Now;
                    OnLog?.Invoke($"图像存档失败: {ex.Message}", true);
                }
                return false;
            }
        }

        /// <summary>已保存的总张数（只读快照，可能不是最新值）</summary>
        public long SavedCount => _counter;

        /// <summary>
        /// 删除超过保留天数的日期目录
        /// </summary>
        private void CleanupOld(DateTime now)
        {
            try
            {
                if (!Directory.Exists(_root)) return;

                DateTime limit = now.Date.AddDays(-_keepDays);

                foreach (var dir in Directory.GetDirectories(_root))
                {
                    string name = Path.GetFileName(dir);

                    // 目录名是 yyyy-MM-dd 形式的才处理，避免误删别的目录
                    if (!DateTime.TryParseExact(name, "yyyy-MM-dd",
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None, out DateTime d))
                        continue;

                    if (d < limit)
                    {
                        try
                        {
                            Directory.Delete(dir, true);
                            OnLog?.Invoke($"已清理过期图像目录: {name}", false);
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }
    }
}