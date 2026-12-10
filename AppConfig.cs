using System;
using System.IO;
using Newtonsoft.Json;

namespace Camerasample
{
    /// <summary>
    /// 程序配置（从 AppConfig.json 读取，可热改）
    ///
    /// 为什么要配置文件：
    ///   以前这些值全写死在代码里，换一个工件规格（比如测 5 角硬币）
    ///   就要改代码、重新编译、重新部署。
    ///   工业软件的标准做法是：参数放配置文件，现场改了重启就生效。
    ///
    /// 文件位置：程序运行目录下的 AppConfig.json
    /// 文件不存在时：自动用下面字段的默认值，并生成一份 JSON 出来
    /// </summary>
    public class AppConfig
    {
        // ============================================================
        //  标定参数
        // ============================================================

        /// <summary>
        /// 像素 → 毫米的换算系数（核心标定值）
        ///
        /// 来源：用精度 ±5μm 的棋盘格标定板（格距 6mm）实测
        ///   拍摄条件：硬币与标定板同一平面，曝光 4000μs
        ///   方法：中心 ROI 投影法 + 自相关求格子周期
        ///   两帧实测周期 151.224 / 151.500 px → 0.039676 / 0.039757
        ///   综合取 0.039717
        ///
        /// 什么时候要改：相机或镜头位置移动后，必须重新标定
        /// </summary>
        public double MmPerPixel { get; set; } = 0.039717;

        // ============================================================
        //  判定参数
        // ============================================================

        /// <summary>
        /// 工件标称尺寸（毫米）
        ///   1 元硬币 = 25.00 mm
        ///   5 角硬币 = 20.50 mm
        /// </summary>
        public double NominalMm { get; set; } = 25.00;

        /// <summary>
        /// 公差（毫米，正负对称）
        ///   0.10 表示 25.00 ± 0.10，即 24.90 ~ 25.10 判 OK
        /// </summary>
        public double ToleranceMm { get; set; } = 0.10;

        // ============================================================
        //  Modbus 从站参数
        // ============================================================

        /// <summary>Modbus TCP 监听端口。502 是标准端口但需要管理员权限；9900 等高端口普通用户可用</summary>
        public int ModbusPort { get; set; } = 502;

        /// <summary>Modbus 从站地址（PLC 要连这个 SlaveID）</summary>
        public byte UnitId { get; set; } = 1;

        /// <summary>保持寄存器数量</summary>
        public int RegisterCount { get; set; } = 100;

        // ============================================================
        //  触发与超时参数
        // ============================================================

        /// <summary>
        /// 单次触发超时（毫秒）
        ///
        /// 从"收到 PLC 触发"开始计时，超过这个时间还没出图/结果，
        /// 就判定失败并给 PLC 回 STATUS_ERROR，避免 PLC 死等。
        ///
        /// 取值建议：曝光时间的 3~5 倍
        ///   曝光 4000μs → 2000ms 绰绰有余
        ///   若为低光场景拉长曝光到 300ms，这里要相应调到 2000 以上
        /// </summary>
        public int TriggerTimeoutMs { get; set; } = 2000;

        // ============================================================
        //  相机参数
        // ============================================================

        /// <summary>曝光时间（微秒）。4000 = 4ms</summary>
        public float ExposureUs { get; set; } = 4000f;

        /// <summary>增益（dB）。背光场景用 0 即可</summary>
        public float Gain { get; set; } = 0f;

        /// <summary>取流缓冲区节点数（影响突发帧的缓存深度）</summary>
        public int ImageNodeNum { get; set; } = 5;

        // ============================================================
        //  掉线重连参数（被动触发：连续失败才重连）
        // ============================================================

        /// <summary>
        /// 连续失败多少次才认为相机掉线，开始重连流程
        ///
        /// 为什么不能掉 1 次就重连：
        ///   偶发的网络抖动、单帧丢失是正常的，
        ///   每次抖动都重连会让产线频繁中断。
        /// </summary>
        public int ReconnectFailThreshold { get; set; } = 3;

        /// <summary>重连基础延迟（毫秒）。实际延迟按指数退避：1倍、2倍、4倍……</summary>
        public int ReconnectDelayMs { get; set; } = 500;

        /// <summary>重连最大延迟（毫秒），防止指数退避无限增长</summary>
        public int ReconnectMaxDelayMs { get; set; } = 10000;

        // ============================================================
        //  文件保存参数
        // ============================================================

        /// <summary>是否保存 NG 图像（排查问题最重要的资料）</summary>
        public bool SaveNgImages { get; set; } = true;

        /// <summary>是否保存所有图像（调试用，会占大量磁盘）</summary>
        public bool SaveAllImages { get; set; } = false;

        /// <summary>图像保存根目录（相对程序目录）</summary>
        public string ImageSaveDir { get; set; } = "Images";

        /// <summary>超过这个天数（天）的图像自动清理为 0 则永不清理</summary>
        public int ImageKeepDays { get; set; } = 7;

        // ============================================================
        //  日志参数
        // ============================================================

        /// <summary>日志文件目录（相对程序目录）</summary>
        public string LogDir { get; set; } = "Logs";

        /// <summary>日志按天切分文件，保留天数</summary>
        public int LogKeepDays { get; set; } = 30;

        // ============================================================
        //  配方参数
        // ============================================================

        /// <summary>配方文件目录（相对程序目录）</summary>
        public string RecipeDir { get; set; } = "Recipes";

        /// <summary>
        /// 上次使用的配方名。
        /// 程序启动时优先选中它，避免每次重启都要手动切一次。
        /// </summary>
        public string LastRecipe { get; set; } = "";

        // ============================================================
        //  数据库参数（SQL Server 检测记录）
        // ============================================================

        /// <summary>是否启用数据库记录。关掉也能正常测量，只是不留档</summary>
        public bool EnableDatabase { get; set; } = true;

        /// <summary>
        /// SQL Server 地址。
        ///   "." 或 "localhost" = 本机默认实例
        ///   "192.168.1.10" = 远程
        ///   "192.168.1.10\SQLEXPRESS" = 带实例名
        /// </summary>
        public string DbServer { get; set; } = ".";

        /// <summary>数据库名（不存在时程序会自动创建）</summary>
        public string DbName { get; set; } = "CoinVision";

        // ============================================================
        //  加载 / 保存
        // ============================================================

        /// <summary>配置文件完整路径（程序目录下的 AppConfig.json）</summary>
        [JsonIgnore]
        public static string DefaultPath =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AppConfig.json");

        /// <summary>
        /// 从文件加载配置。
        /// 文件不存在 → 生成一份默认配置并返回默认值
        /// 文件格式错误 → 抛出异常（调用方应提示用户，不能静默用默认值，否则现场改错了也不知道）
        /// </summary>
        public static AppConfig Load(string path = null)
        {
            path = path ?? DefaultPath;

            if (!File.Exists(path))
            {
                var def = new AppConfig();
                def.Save(path);
                return def;
            }

            string json = File.ReadAllText(path, System.Text.Encoding.UTF8);
            var cfg = JsonConvert.DeserializeObject<AppConfig>(json);

            if (cfg == null)
                throw new InvalidOperationException($"配置文件内容为空或格式错误: {path}");

            // 合法性检查：明显错误的参数直接拒绝，避免带病运行
            cfg.Validate();
            return cfg;
        }

        /// <summary>保存到文件（格式化输出，方便人工编辑）</summary>
        public void Save(string path = null)
        {
            path = path ?? DefaultPath;
            string json = JsonConvert.SerializeObject(this, Formatting.Indented);
            File.WriteAllText(path, json, System.Text.Encoding.UTF8);
        }

        /// <summary>
        /// 参数合法性检查。
        /// 这些检查能挡住"配置文件被改坏"导致的各种奇怪故障。
        /// </summary>
        public void Validate()
        {
            if (MmPerPixel <= 0 || MmPerPixel > 1)
                throw new InvalidOperationException($"MmPerPixel 非法({MmPerPixel})，应在 0~1 之间");

            if (NominalMm <= 0)
                throw new InvalidOperationException($"NominalMm 非法({NominalMm})");

            if (ToleranceMm <= 0)
                throw new InvalidOperationException($"ToleranceMm 非法({ToleranceMm})");

            if (ModbusPort <= 0 || ModbusPort > 65535)
                throw new InvalidOperationException($"ModbusPort 非法({ModbusPort})");

            if (TriggerTimeoutMs < 100)
                throw new InvalidOperationException($"TriggerTimeoutMs 非法({TriggerTimeoutMs})，至少 100ms");

            if (ExposureUs <= 0)
                throw new InvalidOperationException($"ExposureUs 非法({ExposureUs})");

            if (ReconnectFailThreshold < 1)
                throw new InvalidOperationException($"ReconnectFailThreshold 非法({ReconnectFailThreshold})，至少为 1");
        }
    }
}