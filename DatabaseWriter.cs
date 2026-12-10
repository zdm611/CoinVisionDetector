using System;
using System.Data;
using System.Data.SqlClient;

namespace Camerasample
{
    /// <summary>
    /// SQL Server 检测记录数据库。
    ///
    /// 设计要点：
    ///   ① 连接串来自 AppConfig.json，改配置就能换库
    ///   ② 用 Windows 身份验证（Integrated Security），不用在配置里存密码
    ///   ③ 每次检测写一条记录，同步写
    ///   ④ 写库失败【绝不影响生产】：记录失败只写日志，测量照常进行
    ///   ⑤ 服务暂停时暂不写入，等恢复后继续写
    ///
    /// 表结构（见 CreateTableScript）：
    ///   dbo.MeasureRecord   -- 每件工件的测量结果
    ///   dbo.RecipeChange    -- 配方切换记录（追溯用）
    /// </summary>
    public class DatabaseWriter
    {
        // ============================================================
        //  字段
        // ============================================================

        /// <summary>完整连接字符串</summary>
        private readonly string _connStr;

        /// <summary>是否启用数据库记录</summary>
        private readonly bool _enabled;

        /// <summary>写库锁：SqlConnection 不是线程安全的，串行化写入</summary>
        private readonly object _lock = new object();

        /// <summary>上次写失败的时间（限流，避免每帧刷屏）</summary>
        private DateTime _lastErrorLog = DateTime.MinValue;

        /// <summary>累计写入成功条数</summary>
        private long _okCount;

        /// <summary>累计写入失败条数</summary>
        private long _failCount;

        /// <summary>数据库是否可用（最近一次写是否成功）</summary>
        public bool IsAvailable { get; private set; }

        /// <summary>日志回调</summary>
        public event Action<string, bool> OnLog;

        // ============================================================
        //  构造
        // ============================================================

        /// <summary>
        /// 创建数据库写入器
        /// </summary>
        /// <param name="cfg">程序配置（提供连接串和开关）</param>
        public DatabaseWriter(AppConfig cfg)
        {
            _enabled = cfg.EnableDatabase;

            string server = string.IsNullOrWhiteSpace(cfg.DbServer) ? "." : cfg.DbServer;
            string db = string.IsNullOrWhiteSpace(cfg.DbName) ? "CoinVision" : cfg.DbName;

            _connStr = $"Server={server};Database={db};Integrated Security=True;" +
                       $"Connect Timeout=5;TrustServerCertificate=True;";

            Log($"数据库配置: Server={server}, Database={db}, 启用={_enabled}", false);
        }

        // ============================================================
        //  建库建表
        // ============================================================

        /// <summary>
        /// 建库建表脚本。
        ///
        /// 分两步执行（先用 master 建库，再连到业务库建表），
        /// 因为 CREATE DATABASE 不能在目标库的上下文里执行。
        /// </summary>
        private static readonly string CreateDbScript = @"
IF NOT EXISTS (SELECT name FROM sys.databases WHERE name = N'{0}')
    CREATE DATABASE [{0}];
";

        /// <summary>
        /// 建表脚本。可重复执行（IF NOT EXISTS 保护）。
        ///
        /// 字段说明：
        ///   Id              自增主键
        ///   MeasureTime     测量时间（精确到毫秒）
        ///   SequenceNo      PLC 写入的工件序列号
        ///   Status          0=忙 1=OK 2=NG 3=未找到 4=错误
        ///   DiamMm          实测直径（毫米，3 位小数）
        ///   DiamReg         写回 Modbus 的寄存器值（×100 的整数）
        ///   NominalMm       当时的标称值
        ///   ToleranceMm     当时的公差
        ///   DeviationMm     偏差 = DiamMm - NominalMm（便于统计）
        ///   RecipeName      当时用的配方名
        ///   MmPerPixel      当时的标定值
        ///   ElapsedMs       单件端到端耗时（毫米，含触发到写回）
        ///   IsNgImage       是否有 NG 图像存档（便于事后找图）
        /// </summary>
        private static readonly string CreateTableScript = @"
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'MeasureRecord')
BEGIN
    CREATE TABLE dbo.MeasureRecord
    (
        Id              BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        MeasureTime     DATETIME2(3)   NOT NULL,
        SequenceNo      INT            NOT NULL,
        Status          TINYINT        NOT NULL,
        DiamMm          DECIMAL(10,3)  NOT NULL,
        DiamReg         INT            NOT NULL,
        NominalMm       DECIMAL(10,3)  NOT NULL,
        ToleranceMm     DECIMAL(10,3)  NOT NULL,
        DeviationMm     DECIMAL(10,3)  NOT NULL,
        RecipeName      NVARCHAR(64)   NOT NULL,
        MmPerPixel      DECIMAL(12,8)  NOT NULL,
        ElapsedMs       INT            NOT NULL,
        IsNgImage       BIT            NOT NULL
    );

    -- 按时间查询是最常用的（日报、追溯），建索引
    CREATE INDEX IX_MeasureRecord_Time ON dbo.MeasureRecord(MeasureTime DESC);
    -- 按序列号追溯也用得上
    CREATE INDEX IX_MeasureRecord_Seq  ON dbo.MeasureRecord(SequenceNo);
END

IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'RecipeChange')
BEGIN
    CREATE TABLE dbo.RecipeChange
    (
        Id          BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        ChangeTime  DATETIME2(3)   NOT NULL,
        FromRecipe  NVARCHAR(64)   NOT NULL,
        ToRecipe    NVARCHAR(64)   NOT NULL,
        Operator    NVARCHAR(64)   NOT NULL,
        Note        NVARCHAR(256)  NOT NULL
    );
END
";

        /// <summary>
        /// 初始化数据库：建库、建表。
        /// 返回是否成功（失败不抛异常，只记日志——没有数据库程序也要能跑）。
        /// </summary>
        public bool Initialize()
        {
            if (!_enabled)
            {
                Log("数据库记录已禁用（配置里 EnableDatabase=false）", false);
                return false;
            }

            try
            {
                string dbName = ParseDatabaseName();

                // ① 先连 master 建库
                string masterConn = _connStr.Replace($"Database={dbName}", "Database=master");
                using (var conn = new SqlConnection(masterConn))
                {
                    conn.Open();
                    using (var cmd = new SqlCommand(string.Format(CreateDbScript, dbName), conn))
                    {
                        cmd.CommandTimeout = 15;
                        cmd.ExecuteNonQuery();
                    }
                }

                // ② 再连目标库建表
                using (var conn = new SqlConnection(_connStr))
                {
                    conn.Open();
                    using (var cmd = new SqlCommand(CreateTableScript, conn))
                    {
                        cmd.CommandTimeout = 15;
                        cmd.ExecuteNonQuery();
                    }
                }

                IsAvailable = true;
                Log($"数据库就绪: {dbName}", false);
                return true;
            }
            catch (Exception ex)
            {
                IsAvailable = false;
                Log($"数据库初始化失败（记录功能不可用，测量不受影响）: {ex.Message}", true);
                return false;
            }
        }

        /// <summary>从连接串里取出数据库名</summary>
        private string ParseDatabaseName()
        {
            var b = new SqlConnectionStringBuilder(_connStr);
            return string.IsNullOrWhiteSpace(b.InitialCatalog) ? "CoinVision" : b.InitialCatalog;
        }

        // ============================================================
        //  写入测量记录
        // ============================================================

        /// <summary>
        /// 一条测量记录。用参数化 SQL 写入，不用拼字符串（防注入 + 类型安全）。
        /// </summary>
        public void WriteMeasure(DateTime time, ushort seq, ushort status,
            double diamMm, int diamReg, double nominalMm, double toleranceMm,
            string recipeName, double mmPerPixel, double elapsedMs, bool hasNgImage)
        {
            if (!_enabled) return;

            lock (_lock)
            {
                try
                {
                    using (var conn = new SqlConnection(_connStr))
                    {
                        conn.Open();
                        using (var cmd = new SqlCommand(@"
INSERT INTO dbo.MeasureRecord
    (MeasureTime, SequenceNo, Status, DiamMm, DiamReg,
     NominalMm, ToleranceMm, DeviationMm, RecipeName, MmPerPixel, ElapsedMs, IsNgImage)
VALUES
    (@t, @seq, @st, @d, @dr, @nom, @tol, @dev, @rec, @mpp, @ms, @ng);", conn))
                        {
                            cmd.CommandTimeout = 5;
                            cmd.Parameters.Add("@t", SqlDbType.DateTime2).Value = time;
                            cmd.Parameters.Add("@seq", SqlDbType.Int).Value = (int)seq;
                            cmd.Parameters.Add("@st", SqlDbType.TinyInt).Value = (byte)status;
                            cmd.Parameters.Add("@d", SqlDbType.Decimal).Value = Math.Round((decimal)diamMm, 3);
                            cmd.Parameters.Add("@dr", SqlDbType.Int).Value = diamReg;
                            cmd.Parameters.Add("@nom", SqlDbType.Decimal).Value = Math.Round((decimal)nominalMm, 3);
                            cmd.Parameters.Add("@tol", SqlDbType.Decimal).Value = Math.Round((decimal)toleranceMm, 3);
                            cmd.Parameters.Add("@dev", SqlDbType.Decimal).Value = Math.Round((decimal)(diamMm - nominalMm), 3);
                            cmd.Parameters.Add("@rec", SqlDbType.NVarChar, 64).Value = recipeName ?? "";
                            cmd.Parameters.Add("@mpp", SqlDbType.Decimal).Value = Math.Round((decimal)mmPerPixel, 8);
                            cmd.Parameters.Add("@ms", SqlDbType.Int).Value = (int)Math.Round(elapsedMs);
                            cmd.Parameters.Add("@ng", SqlDbType.Bit).Value = hasNgImage;

                            cmd.ExecuteNonQuery();
                        }
                    }

                    IsAvailable = true;
                    System.Threading.Interlocked.Increment(ref _okCount);
                }
                catch (Exception ex)
                {
                    IsAvailable = false;
                    System.Threading.Interlocked.Increment(ref _failCount);

                    // 限流：每 30 秒最多报一次错，避免数据库长时间不可用把日志刷爆
                    if ((DateTime.Now - _lastErrorLog).TotalSeconds > 30)
                    {
                        _lastErrorLog = DateTime.Now;
                        Log($"写数据库失败: {ex.Message}", true);
                    }
                }
            }
        }

        // ============================================================
        //  写入配方切换记录
        // ============================================================

        /// <summary>
        /// 记录一次配方切换（追溯用：什么时候、从哪套切到哪套、谁操作的）。
        /// </summary>
        public void WriteRecipeChange(DateTime time, string from, string to,
            string oper, string note)
        {
            if (!_enabled) return;

            lock (_lock)
            {
                try
                {
                    using (var conn = new SqlConnection(_connStr))
                    {
                        conn.Open();
                        using (var cmd = new SqlCommand(@"
INSERT INTO dbo.RecipeChange (ChangeTime, FromRecipe, ToRecipe, Operator, Note)
VALUES (@t, @f, @to, @op, @n);", conn))
                        {
                            cmd.CommandTimeout = 5;
                            cmd.Parameters.Add("@t", SqlDbType.DateTime2).Value = time;
                            cmd.Parameters.Add("@f", SqlDbType.NVarChar, 64).Value = from ?? "";
                            cmd.Parameters.Add("@to", SqlDbType.NVarChar, 64).Value = to ?? "";
                            cmd.Parameters.Add("@op", SqlDbType.NVarChar, 64).Value = oper ?? "";
                            cmd.Parameters.Add("@n", SqlDbType.NVarChar, 256).Value = note ?? "";
                            cmd.ExecuteNonQuery();
                        }
                    }
                }
                catch (Exception ex)
                {
                    if ((DateTime.Now - _lastErrorLog).TotalSeconds > 30)
                    {
                        _lastErrorLog = DateTime.Now;
                        Log($"写配方切换记录失败: {ex.Message}", true);
                    }
                }
            }
        }

        // ============================================================
        //  测试连接
        // ============================================================

        /// <summary>
        /// 测试数据库连接（界面上「测试连接」按钮用）。
        /// </summary>
        /// <returns>成功返回 null，失败返回错误信息</returns>
        public string TestConnection()
        {
            try
            {
                using (var conn = new SqlConnection(_connStr))
                {
                    conn.Open();
                    using (var cmd = new SqlCommand("SELECT 1", conn))
                        cmd.ExecuteScalar();
                }
                IsAvailable = true;
                return null;
            }
            catch (Exception ex)
            {
                IsAvailable = false;
                return ex.Message;
            }
        }

        // ============================================================
        //  统计
        // ============================================================

        /// <summary>累计写入成功条数</summary>
        public long OkCount => _okCount;

        /// <summary>累计写入失败条数</summary>
        public long FailCount => _failCount;

        private void Log(string msg, bool isError)
        {
            try { OnLog?.Invoke(msg, isError); } catch { }
        }
    }
}