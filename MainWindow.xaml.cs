using HalconDotNet;
using MvCameraControl;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input; 
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Camerasample
{   /*【Modbus TCP 从站 + 软触发流程】

  【阶段 1：PLC 写触发】
   ① PLC 写 40001 = 1（Write Single Register, FC=0x06）
   ② ModbusTcpServer 收包 → 判忙 → 状态位置"忙"
   ③ 触发 OnTrigger 事件（在 Socket 线程上，必须立刻返回）

  【阶段 2：软触发相机】
   ① SetCommandValue("TriggerSoftware") 让相机曝光一次
   ② 相机 SDK 回调 OnFrameGrabed 收到这一帧
   ③ 帧打上 IsTriggered 标记，塞进处理队列

  【阶段 3：检测】
   ① 处理线程从队列取出帧
   ② HalconCoinDetector.Detect → 圆心、半径、直径
   ③ 结果写回 40002(状态) / 40003(直径×100) / 40005(完成标志=1)
   ④ 40001 复位为 0，解除忙锁，等待下一次触发

  【阶段 4：PLC 读结果】
   ① PLC 读 40002~40005（Read Holding Registers, FC=0x03）
   ② 看到 40005=1 即知结果就绪

  【阶段 5：断开】
   ① 客户端断开 / 网络异常 → 清理连接
   ② 回到监听状态，等待重连
*/
    //============================================================
    //  新增：两个数据类（给"处理线程"用的）
    //============================================================

    /// <summary>一帧图像数据（从回调传给处理线程）</summary>
    public class FrameData
    {
        public byte[] Data;   // 灰度像素，长度 = W*H
        public int W, H;      // 宽高

        // ===== 软触发用 =====
        // 这帧是不是 PLC 触发产生的？是的话检测完要回写 Modbus
        public bool IsTriggered;
        public ushort TriggerSeq;   // 对应的 PLC 序列号（40004）
    }

    /// <summary>一帧的检测结果（从处理线程传回 UI）</summary>
    public class DetectionResult
    {
        public bool Found;       // 有没有找到硬币
        public double Cx, Cy, R; // 圆心、半径（单位：像素）
        public double DiamMm;    // 直径（毫米）
        public int FrameW, FrameH;
    }

    /// <summary>
    /// MainWindow.xaml 的交互逻辑
    /// </summary>
    public partial class MainWindow : Window
    {   
        //日志配置       
        public enum LogLevel { Info, Ok, Warn, Error }
        private static readonly SolidColorBrush ColorInfo = new SolidColorBrush(Color.FromRgb(148, 163, 184));
        private static readonly SolidColorBrush ColorOK = new SolidColorBrush(Color.FromRgb(74, 222, 128));
        private static readonly SolidColorBrush ColorWarn = new SolidColorBrush(Color.FromRgb(251, 191, 36));
        private static readonly SolidColorBrush ColorError = new SolidColorBrush(Color.FromRgb(248, 113, 113));

        // ===== 新增：处理线程（方案 B）=====
        private System.Collections.Concurrent.BlockingCollection<FrameData> _processQueue;//线程安全阻塞队列
        private System.Threading.CancellationTokenSource _processCts;//取消源
        private readonly object _resultLock = new object();
        private DetectionResult _latestResult;
        private bool _hasNewResult;

        // ===== 标定值（像素 → 毫米）=====
        // 来源：用精度 ±5μm 的棋盘格标定板实测（格距 6mm）
        //   拍摄条件：硬币与标定板同一平面（硬币压在板上），曝光 4000μs
        //   方法：中心 ROI 投影法 + 自相关求格子周期
        //   两帧实测：周期 151.224 / 151.500 px
        //   → 横向 0.039676，纵向 0.039757
        //   → 综合 0.039717
        // 旧值 0.0404 是早期手算的，偏大约 0.9%
        private const double MM_PER_PIXEL = 0.039717;

        // ===== 标定与判定参数：已移到 AppConfig.json，不再写死在代码里 =====
        // （旧常量 MM_PER_PIXEL / NOMINAL_MM / TOLERANCE_MM 已移除，
        //   现在通过 _cfg.MmPerPixel / _cfg.NominalMm / _cfg.ToleranceMm 访问）

        /// <summary>Halcon 硬币检测器（亚像素边缘 + 径向射线拟合）</summary>
        private HalconCoinDetector _halcon;

        /// <summary>调试计数：连续检测帧计到 30 时打一条日志，避免刷屏</summary>
        private int _debugCount;

        /// <summary>Modbus TCP 从站服务端</summary>
        private ModbusTcpServer _modbus;

        /// <summary>已发出软触发、正在等待相机出帧</summary>
        private volatile bool _waitingForTrigger;

        /// <summary>本次触发的序列号（PLC 写入的 40004）</summary>
        private ushort _triggerSeq;

        /// <summary>累计触发次数（收到 PLC 写 40001=1）</summary>
        private long _triggerCount;

        /// <summary>累计出结果次数（成功或失败都算）</summary>
        private long _resultCount;

        /// <summary>累计因"忙"被拒绝的触发次数</summary>
        private long _busyRejectCount;

        /// <summary>触发超时定时器：相机迟迟不出图时给 PLC 回错误，避免死等</summary>
        private DispatcherTimer _triggerTimeoutTimer;

        /// <summary>单件节拍计时器：从"收到触发"到"结果写回 Modbus"</summary>
        private readonly System.Diagnostics.Stopwatch _triggerStartWatch = new System.Diagnostics.Stopwatch();

        // ============================================================
        //  新增：配置 / 日志 / 存档 / 相机管理
        // ============================================================

        /// <summary>程序配置（AppConfig.json）</summary>
        private AppConfig _cfg;

        /// <summary>文件日志（按天切分到 Logs\yyyy-MM-dd.log）</summary>
        private FileLogger _fileLogger;

        /// <summary>图像存档器（NG 图存到 Images\日期\NG\）</summary>
        private ImageArchiver _archiver;

        /// <summary>相机管理器（连接、取流、掉线自动重连）</summary>
        private CameraManager _camera;

        /// <summary>配方管理器（多套工件参数切换）</summary>
        private RecipeManager _recipes;

        /// <summary>SQL Server 检测记录写入器</summary>
        private DatabaseWriter _db;

        /// <summary>防止配方切换时 ComboBox 事件递归触发</summary>
        private bool _recipeUiUpdating;

        // ============================================================
        //  本班统计（界面上显示，程序重启清零）
        // ============================================================

        /// <summary>本班检测总数</summary>
        private long _statTotal;

        /// <summary>本班 OK 数</summary>
        private long _statOk;

        /// <summary>本班 NG 数（含未找到、错误）</summary>
        private long _statNg;

        // ============================================================
        //  图像缓冲
        // ============================================================

        /// <summary>保护 _latestData / _hasNewFrame 的锁</summary>
        private readonly object _frameLock = new object();

        /// <summary>最新一帧的像素数据（供 UI 渲染）</summary>
        private byte[] _latestData;

        /// <summary>最新帧的宽</summary>
        private int _lw;
        /// <summary>最新帧的高</summary>
        private int _lh;
        /// <summary>是否有未渲染的新帧</summary>
        private bool _hasNewFrame;

        /// <summary>WPF 位图（显示用）</summary>
        private WriteableBitmap _wbImg;

        // ============================================================
        //  定时器与统计
        // ============================================================

        /// <summary>界面渲染定时器（33ms = 约 30fps）</summary>
        private readonly DispatcherTimer _renderFrameTimer;

        /// <summary>渲染间隔（毫秒）</summary>
        private int renderFrameTimer_Interval = 33;

        /// <summary>每秒刷新一次统计信息</summary>
        private readonly DispatcherTimer _statTimer;

        /// <summary>相机出了多少帧</summary>
        private long _camFrameCount;
        /// <summary>界面画了多少次</summary>
        private long _renderFrameCount;
        /// <summary>丢帧数（旧帧还没渲染就被新帧覆盖）</summary>
        private long _droppedCount;
        /// <summary>上一秒的相机帧计数（算差值用）</summary>
        private int _lastCamCount;
        /// <summary>上一秒的渲染计数</summary>
        private int _lastRenderCount;
        /// <summary>FPS 计算用的秒表</summary>
        private readonly System.Diagnostics.Stopwatch _fpsWatch = System.Diagnostics.Stopwatch.StartNew();

        public MainWindow()
        {
            InitializeComponent();

            // ===== ① 加载配置（失败就用默认值，但要告诉用户）=====
            try
            {
                _cfg = AppConfig.Load();
            }
            catch (Exception ex)
            {
                _cfg = new AppConfig();
                MessageBox.Show($"配置文件读取失败，已使用默认参数：\n{ex.Message}",
                    "配置错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            // ===== ② 文件日志 =====
            _fileLogger = new FileLogger(_cfg.LogDir, _cfg.LogKeepDays);
            _fileLogger.Info("======================== 程序启动 ========================");
            _fileLogger.Info($"配置: mm/px={_cfg.MmPerPixel}, 标称={_cfg.NominalMm}±{_cfg.ToleranceMm}, " +
                             $"端口={_cfg.ModbusPort}, 曝光={_cfg.ExposureUs}μs");

            // ===== ③ 图像存档 =====
            _archiver = new ImageArchiver(_cfg.ImageSaveDir, _cfg.SaveNgImages,
                                          _cfg.SaveAllImages, _cfg.ImageKeepDays);
            _archiver.OnLog += (msg, err) => Log(msg, err ? LogLevel.Error : LogLevel.Info);
            // 序号续接的提示要在这里打：构造期间 OnLog 还没订阅，事件会丢
            if (_archiver.InitialSequence > 0)
                Log($"图像存档：已有历史文件，序号从 {_archiver.InitialSequence + 1} 续接", LogLevel.Info);

            // ===== ④ 相机管理器 =====
            _camera = new CameraManager(_cfg);
            _camera.OnLog += (msg, err) => Log(msg, err ? LogLevel.Error : LogLevel.Info);
            _camera.OnFrame += CameraOnFrame;
            _camera.OnStateChanged += CameraOnStateChanged;
            _camera.OnReconnected += CameraOnReconnected;

            // ===== ⑤ 配方管理 =====
            _recipes = new RecipeManager(_cfg.RecipeDir);
            _recipes.OnLog += (msg, err) => Log(msg, err ? LogLevel.Error : LogLevel.Info);
            _recipes.LoadAll(_cfg, _cfg.LastRecipe);

            // 用当前配方覆盖运行参数（配方优先于 AppConfig 里的默认值）
            ApplyRecipeToConfig(_recipes.Current);

            // ===== ⑥ Halcon 检测器（标定值来自当前配方）=====
            _halcon = new HalconCoinDetector(_cfg.MmPerPixel);

            // ===== ⑦ 数据库 =====
            _db = new DatabaseWriter(_cfg);
            _db.OnLog += (msg, err) => Log(msg, err ? LogLevel.Error : LogLevel.Info);
            // 建库建表放后台跑：万一是远程库连不上，不能卡住界面启动
            Task.Run(() =>
            {
                bool ok = _db.Initialize();
                Dispatcher.BeginInvoke(new Action(() => UpdateDbUi(ok ? "已连接" : "未连接", ok)));
            });

            // ===== ⑧ 界面定时器 =====
            _renderFrameTimer = new DispatcherTimer();
            _renderFrameTimer.Interval = TimeSpan.FromMilliseconds(renderFrameTimer_Interval);
            _renderFrameTimer.Tick += (s, e) => RenderFrame();
            _renderFrameTimer.Start();

            // ===== ⑨ 配方下拉框初始化 =====
            RefreshRecipeCombo();

            Log("程序启动", LogLevel.Info);
            Log(HalconCoinDetector.GetVersionInfo(), LogLevel.Info);
            Log($"当前配方: {_recipes.CurrentName}  mm/px={_cfg.MmPerPixel}  " +
                $"标称 {_cfg.NominalMm}±{_cfg.ToleranceMm} mm", LogLevel.Info);

            _statTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _statTimer.Tick += (s, e) => UpdateFps();
            _statTimer.Start();
        }

        // ============================================================
        //  配方
        // ============================================================

        /// <summary>
        /// 把配方的参数写进运行配置。
        /// 检测、判定、相机参数都从 _cfg 读，所以只需要改 _cfg。
        /// </summary>
        private void ApplyRecipeToConfig(Recipe r)
        {
            if (r == null) return;

            _cfg.MmPerPixel = r.MmPerPixel;
            _cfg.NominalMm = r.NominalMm;
            _cfg.ToleranceMm = r.ToleranceMm;
            _cfg.ExposureUs = r.ExposureUs;
            _cfg.LastRecipe = r.Name;
        }

        /// <summary>
        /// 刷新配方下拉框内容（重建列表，保持当前选中）
        /// </summary>
        private void RefreshRecipeCombo()
        {
            _recipeUiUpdating = true;
            try
            {
                CmbRecipe.Items.Clear();
                foreach (var r in _recipes.Recipes)
                    CmbRecipe.Items.Add(r.Name);

                CmbRecipe.SelectedItem = _recipes.CurrentName;

                // 参数输入框填当前配方值
                LoadRecipeToUi(_recipes.Current);
            }
            finally
            {
                _recipeUiUpdating = false;
            }
        }

        /// <summary>把配方值填到右侧输入框</summary>
        private void LoadRecipeToUi(Recipe r)
        {
            if (r == null) return;
            TxtMmPerPixel.Text = r.MmPerPixel.ToString("F6");
            TxtNominal.Text = r.NominalMm.ToString("F3");
            TxtTolerance.Text = r.ToleranceMm.ToString("F3");
            TxtExposure.Text = r.ExposureUs.ToString("F0");
        }

        /// <summary>
        /// 从右侧输入框读取参数，校验后写回配方对象。
        /// 任一输入非法则整体失败（不半途修改，避免参数只改了一半）。
        /// </summary>
        private bool ReadRecipeFromUi(out Recipe updated)
        {
            updated = null;

            if (!double.TryParse(TxtMmPerPixel.Text.Trim(), out double mpp) || mpp <= 0 || mpp > 1)
            {
                Log($"标定值非法: {TxtMmPerPixel.Text}（应在 0~1 之间）", LogLevel.Error);
                return false;
            }
            if (!double.TryParse(TxtNominal.Text.Trim(), out double nom) || nom <= 0)
            {
                Log($"标称值非法: {TxtNominal.Text}", LogLevel.Error);
                return false;
            }
            if (!double.TryParse(TxtTolerance.Text.Trim(), out double tol) || tol <= 0)
            {
                Log($"公差非法: {TxtTolerance.Text}", LogLevel.Error);
                return false;
            }
            if (!float.TryParse(TxtExposure.Text.Trim(), out float exp) || exp <= 0)
            {
                Log($"曝光非法: {TxtExposure.Text}", LogLevel.Error);
                return false;
            }

            var cur = _recipes.Current;
            updated = new Recipe
            {
                Name = cur.Name,
                MmPerPixel = mpp,
                NominalMm = nom,
                ToleranceMm = tol,
                ExposureUs = exp
            };
            return true;
        }

        /// <summary>下拉框切换配方</summary>
        private void CmbRecipe_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_recipeUiUpdating) return;

            string name = CmbRecipe.SelectedItem as string;
            if (string.IsNullOrEmpty(name)) return;

            string from = _recipes.CurrentName;
            float oldExposure = _cfg.ExposureUs;

            if (!_recipes.SwitchTo(name)) return;

            // 配方参数生效
            ApplyRecipeToConfig(_recipes.Current);

            // 重建检测器（标定值可能变了）
            _halcon = new HalconCoinDetector(_cfg.MmPerPixel);

            // 曝光变了 → 直接下发给相机，不用重开
            // （ExposureTime 是运行时可改的 Float 参数，改完下一帧就生效）
            if (_camera != null && _camera.IsReady && Math.Abs(_cfg.ExposureUs - oldExposure) > 0.5f)
            {
                _camera.SetExposure(_cfg.ExposureUs);
            }

            LoadRecipeToUi(_recipes.Current);
            UpdateStatUi();

            // 记一笔配方切换（追溯用）
            _db?.WriteRecipeChange(DateTime.Now, from, name, Environment.UserName, "界面切换");

            Log($"[配方] 已切换到「{name}」：标称 {_cfg.NominalMm}±{_cfg.ToleranceMm} mm，" +
                $"mm/px={_cfg.MmPerPixel}，曝光 {_cfg.ExposureUs}μs", LogLevel.Ok);
        }

        /// <summary>保存当前配方的参数修改</summary>
        private void BtnRecipeSave_Click(object sender, RoutedEventArgs e)
        {
            if (!ReadRecipeFromUi(out Recipe updated)) return;

            if (!_recipes.Save(updated)) return;

            float oldExposure = _cfg.ExposureUs;
            ApplyRecipeToConfig(updated);
            _halcon = new HalconCoinDetector(_cfg.MmPerPixel);

            // 曝光改了 → 立即下发给相机
            if (_camera != null && _camera.IsReady && Math.Abs(_cfg.ExposureUs - oldExposure) > 0.5f)
            {
                _camera.SetExposure(_cfg.ExposureUs);
            }

            UpdateStatUi();

            Log($"配方「{updated.Name}」参数已保存并生效", LogLevel.Ok);
        }

        /// <summary>新建配方（以当前配方为模板）</summary>
        private void BtnRecipeNew_Click(object sender, RoutedEventArgs e)
        {
            // 简单起见用输入框问名字（不额外做对话框）
            var input = new Window
            {
                Title = "新建配方",
                Width = 340,
                Height = 150,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B)),
                ResizeMode = ResizeMode.NoResize
            };

            var sp = new StackPanel { Margin = new Thickness(16) };
            sp.Children.Add(new TextBlock
            {
                Text = "配方名称（以当前配方参数为模板）",
                Foreground = Brushes.LightGray,
                Margin = new Thickness(0, 0, 0, 8)
            });

            var tb = new TextBox { Height = 28, Text = _recipes.CurrentName + "_副本", FontFamily = new FontFamily("Consolas") };
            sp.Children.Add(tb);

            var okBtn = new Button { Content = "创建", Width = 90, Height = 30, Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
            var created = new List<string>();
            okBtn.Click += (s2, e2) =>
            {
                try
                {
                    var r = _recipes.CreateFromCurrent(tb.Text.Trim());
                    created.Add(r.Name);
                    input.DialogResult = true;
                }
                catch (Exception ex)
                {
                    Log($"新建配方失败: {ex.Message}", LogLevel.Error);
                }
            };
            sp.Children.Add(okBtn);

            input.Content = sp;
            if (input.ShowDialog() == true && created.Count > 0)
            {
                RefreshRecipeCombo();
                CmbRecipe.SelectedItem = created[0];
                Log($"已创建配方「{created[0]}」", LogLevel.Ok);
            }
        }

        /// <summary>
        /// 删除当前选中的配方。
        ///
        /// 设计说明：
        ///   允许删除当前正在用的配方（否则这个按钮永远点不了，
        ///   因为界面上选的总是当前配方），
        ///   但删完会自动切换到剩下的第一份，保证程序始终有可用参数。
        ///
        /// 唯一的硬保护：不能删到一份都不剩。
        /// 另外弹确认框——删除即物理删文件，没有回收站。
        /// </summary>
        private void BtnRecipeDelete_Click(object sender, RoutedEventArgs e)
        {
            string name = _recipes?.CurrentName;
            if (string.IsNullOrEmpty(name)) return;

            // 保护：至少留一份
            if (_recipes.Recipes.Count <= 1)
            {
                MessageBox.Show("这是最后一份配方，不能删除。\n请先新建一份再删这份。",
                    "无法删除", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 删除前确认（物理删文件，无回收站）
            var r = MessageBox.Show($"确定要删除配方「{name}」吗？\n\n" +
                                    "删除后文件会从 Recipes 目录移除，无法恢复。\n" +
                                    "如果删的是当前配方，会自动切换到剩下的第一个。",
                "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (r != MessageBoxResult.Yes) return;

            // RecipeManager.Delete 内部会拒绝删当前配方，先切走再删
            bool wasCurrent = (name == _recipes.CurrentName);
            string fallbackName = null;

            if (wasCurrent)
            {
                // 挑一个别的配方先切过去
                var other = _recipes.Recipes.FirstOrDefault(x => x.Name != name);
                if (other == null)
                {
                    MessageBox.Show("没有其他配方可切换，无法删除。",
                        "无法删除", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                fallbackName = other.Name;
                if (!_recipes.SwitchTo(fallbackName)) return;

                ApplyRecipeToConfig(_recipes.Current);
                _halcon = new HalconCoinDetector(_cfg.MmPerPixel);
                if (_camera != null && _camera.IsReady)
                    _camera.SetExposure(_cfg.ExposureUs);

                _db?.WriteRecipeChange(DateTime.Now, name, fallbackName, Environment.UserName, "删除配方时自动切换");
            }

            if (_recipes.Delete(name))
            {
                RefreshRecipeCombo();
                Log($"配方「{name}」已删除" +
                    (wasCurrent ? $"，已自动切换到「{fallbackName}」" : ""), LogLevel.Ok);
            }
        }

        // ============================================================
        //  数据库
        // ============================================================

        /// <summary>
        /// 更新数据库状态指示。
        ///
        /// ⚠ 内部包了 Dispatcher：本方法会被处理线程调用（CompleteTrigger 里），
        ///   直接改控件会抛跨线程异常并导致处理线程退出。
        /// </summary>
        private void UpdateDbUi(string text, bool ok)
        {
            long okCnt = _db?.OkCount ?? 0;
            long failCnt = _db?.FailCount ?? 0;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                LblDbState.Text = text;
                EllDb.Fill = ok ? Brushes.LimeGreen : Brushes.Gray;
                LblDbStat.Text = failCnt > 0
                    ? $"写入 {okCnt} 条（失败 {failCnt}）"
                    : $"写入 {okCnt} 条";
            }));
        }

        /// <summary>测试数据库连接</summary>
        private void BtnTestDb_Click(object sender, RoutedEventArgs e)
        {
            var db = _db;
            if (db == null) return;

            BtnTestDb.IsEnabled = false;
            Task.Run(() =>
            {
                string err = db.TestConnection();
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    BtnTestDb.IsEnabled = true;
                    if (err == null)
                    {
                        UpdateDbUi("已连接", true);
                        Log("数据库连接正常", LogLevel.Ok);
                    }
                    else
                    {
                        UpdateDbUi("连接失败", false);
                        Log($"数据库连接失败: {err}", LogLevel.Error);
                    }
                }));
            });
        }

        // ============================================================
        //  统计
        // ============================================================

        /// <summary>
        /// 更新界面上的统计数字。
        ///
        /// ⚠ 必须走 Dispatcher：本方法会被处理线程（非 UI 线程）调用，
        ///   直接改 WPF 控件会抛
        ///   "调用线程无法访问此对象，因为另一个线程拥有该对象"，
        ///   而那个异常会让整个处理线程退出 —— 之后所有触发都没人处理，
        ///   表现为"第二次触发超时、第三次忙碌拒绝"。
        /// </summary>
        private void UpdateStatUi()
        {
            long total = Interlocked.Read(ref _statTotal);
            long ok = Interlocked.Read(ref _statOk);
            long ng = Interlocked.Read(ref _statNg);

            Dispatcher.BeginInvoke(new Action(() =>
            {
                LblStatTotal.Text = total.ToString();
                LblStatOk.Text = ok.ToString();
                LblStatNg.Text = ng.ToString();
                LblStatYield.Text = total > 0 ? $"{ok * 100.0 / total:F1}%" : "—";
            }));
        }
        private void UpdateFps()
        {
            double sec = _fpsWatch.Elapsed.TotalSeconds;
            if (sec < 0.5) return;

            int cam = (int)Interlocked.Read(ref _camFrameCount);
            int ren = (int)Interlocked.Read(ref _renderFrameCount);
            long dropped = Interlocked.Read(ref _droppedCount);

            int camFps = (int)Math.Round((cam - _lastCamCount) / sec);
            int renderFps = (int)Math.Round((ren - _lastRenderCount) / sec);

            _lastCamCount = cam;
            _lastRenderCount = ren;
            _fpsWatch.Restart();

            LblFps.Text = $"相机 {camFps} fps  |  渲染 {renderFps} fps  |  丢帧 {dropped}";

            // 有丢帧 → 黄色提示
            LblFps.Foreground = dropped > 0
                ? new SolidColorBrush(Color.FromRgb(251, 191, 36))
                : new SolidColorBrush(Color.FromRgb(56, 189, 248));
        }
        //=============日志===================
        /// <summary>
        /// 输出日志：同时写界面和文件。
        ///
        /// 为什么两处都要写：
        ///   界面只保留最近 200 条，程序一关就没了；
        ///   文件按天切分长期保留，事后能翻回当时的记录。
        ///
        /// 可以从任意线程调用。
        /// </summary>
        /// <param name="message">日志内容</param>
        /// <param name="level">等级（决定界面颜色和文件标签）</param>
        private void Log(string message, LogLevel level = LogLevel.Info)
        {
            // ① 先写文件（快，且不依赖 UI 线程）
            WriteToFile(message, level);

            // ② 再刷界面
            if (Dispatcher.CheckAccess())
            { ApplendLog(message, level); }
            else
            {
                // 用 Background 优先级：让渲染任务先跑，日志稍后再刷
                Dispatcher.BeginInvoke(new Action(() => { ApplendLog(message, level); }),
                    DispatcherPriority.Background);
            }
        }

        /// <summary>
        /// 把日志写进文件。_fileLogger 可能还没创建（构造函数早期的日志），做空值保护。
        /// </summary>
        private void WriteToFile(string message, LogLevel level)
        {
            var fl = _fileLogger;
            if (fl == null) return;

            switch (level)
            {
                case LogLevel.Ok: fl.Ok(message); break;
                case LogLevel.Warn: fl.Warn(message); break;
                case LogLevel.Error: fl.Error(message); break;
                default: fl.Info(message); break;
            }
        }
        private void ApplendLog(string message,LogLevel level)
        {  //匹配日志等级和颜色
            SolidColorBrush Color= ColorInfo; 
            string prefix= "·";
            switch (level)
            {
                case LogLevel.Info:
                    Color = ColorInfo;
                    prefix = "·";
                    break;
                case LogLevel.Ok:
                    Color = ColorOK;
                    prefix = "✓";
                    break;
                case LogLevel.Warn:
                    Color = ColorWarn;
                    prefix = "⚠";
                    break;
                case LogLevel.Error:
                    Color = ColorError;
                    prefix = "⚠";
                    break;
            }
            var item=new TextBlock
            {
                Text = $"[{DateTime.Now:HH:mm:ss:fff}] {prefix} {message}",
                Foreground=Color,
                FontSize=14
            };
           ListLog.Items.Add(item);
            ListLog.ScrollIntoView(ListLog.Items[ListLog.Items.Count - 1]);
            while (ListLog.Items.Count > 200)
            {
                ListLog.Items.RemoveAt(0);
            }

        }
//============================================================
        //  相机：打开 / 帧处理 / 状态变化
        //============================================================

        /// <summary>
        /// 打开相机（在后台线程调用，会阻塞 1~3 秒）。
        ///
        /// 具体连接逻辑已经移到 CameraManager，
        /// 这里只负责：调它、成功后启动处理线程、更新界面提示。
        /// </summary>
        private bool OpenCamera()
        {
            bool ok = _camera.Connect();
            if (!ok)
            {
                // 失败时恢复按钮，允许用户重试
                Dispatcher.BeginInvoke(new Action(() => { BtnOpen.IsEnabled = true; }));
                Log("相机打开失败", LogLevel.Error);
                return false;
            }

            // 启动图像处理线程（检测在这里跑，不占用相机回调线程）
            StartProcessor();

            // 界面提示
            Dispatcher.BeginInvoke(new Action(() =>
            {
                SetWaitHintVisibility(true);
                BtnClose.IsEnabled = true;
            }));

            Log("相机处于软触发模式：等待 PLC 写 40001=1", LogLevel.Info);
            return true;
        }

        /// <summary>
        /// 相机出帧回调（由 CameraManager 在 SDK 取流线程上抛出）。
        ///
        /// ⚠ 这里绝对不能做耗时操作：
        ///   SDK 取流线程被卡住会导致后续帧积压、接收缓冲撑爆。
        ///   所以这里只做三件事：更新预览帧、计数、把帧塞进处理队列。
        /// </summary>
        /// <param name="data">像素数据（已由 CameraManager 深拷贝）</param>
        /// <param name="w">宽</param>
        /// <param name="h">高</param>
        private void CameraOnFrame(byte[] data, int w, int h)
        {
            try
            {
                // ① 更新预览缓冲（供 UI 定时器渲染）
                lock (_frameLock)
                {
                    // 上一帧还没渲染就被新帧覆盖 → 丢帧 +1
                    if (_hasNewFrame)
                        Interlocked.Increment(ref _droppedCount);

                    _latestData = data;
                    _lw = w;
                    _lh = h;
                    _hasNewFrame = true;
                }

                // ② 相机出帧计数
                Interlocked.Increment(ref _camFrameCount);

                // ③ 软触发分支：这一帧是 PLC 触发拍的，需要检测并回写结果
                if (_waitingForTrigger)
                {
                    _waitingForTrigger = false;
                    SetWaitHintVisibility(false);   // 出帧了，隐藏"等待触发"
                    ushort seq = _triggerSeq;

                    // 帧打上标记塞进处理队列，由处理线程做检测
                    bool queued = _processQueue != null &&
                                  _processQueue.TryAdd(new FrameData
                                  {
                                      Data = data,
                                      W = w,
                                      H = h,
                                      IsTriggered = true,   // 标记：这帧要回写 Modbus
                                      TriggerSeq = seq
                                  });

                    if (!queued)
                    {
                        // 队列满（触发模式下很罕见）
                        Log("处理队列已满，本次触发丢失", LogLevel.Error);
                        CompleteTrigger(ModbusProtocol.STATUS_ERROR, 0, seq);
                    }
                    return;   // 触发帧单独走队列，不重复入队
                }

                // ④ 非触发帧（连续模式的预览用）
                _processQueue?.TryAdd(new FrameData { Data = data, W = w, H = h });
            }
            catch (Exception ex)
            {
                // 回调里的异常不能抛回 SDK
                Log($"帧处理异常: {ex.Message}", LogLevel.Error);
            }
        }

        /// <summary>
        /// 相机状态变化（由 CameraManager 通知，可能来自任意线程）。
        ///
        /// 这里做两件事：
        ///   ① 界面显示状态
        ///   ② 相机从"重连中"恢复成"已连接"时，
        ///      要重新允许触发（此前触发会被拒绝）
        /// </summary>
        private void CameraOnStateChanged(CameraManager.CameraState state, string msg)
        {
            string text;
            LogLevel lvl;
            Brush color;

            switch (state)
            {
                case CameraManager.CameraState.Connected:
                    text = "相机已连接";
                    lvl = LogLevel.Ok;
                    color = Brushes.LimeGreen;
                    break;
                case CameraManager.CameraState.Connecting:
                    text = "相机连接中…";
                    lvl = LogLevel.Info;
                    color = Brushes.Gold;
                    break;
                case CameraManager.CameraState.Reconnecting:
                    text = "相机掉线，自动重连中";
                    lvl = LogLevel.Warn;
                    color = Brushes.Orange;
                    break;
                default:
                    text = "相机未连接";
                    lvl = LogLevel.Warn;
                    color = Brushes.Gray;
                    break;
            }

            Log($"[相机] {msg}", lvl);

            Dispatcher.BeginInvoke(new Action(() =>
            {
                // 界面上用 LblModbusStat 旁边的位置显示相机状态
                if (LblCameraState != null)
                {
                    LblCameraState.Text = text;
                    LblCameraState.Foreground = color;
                }
            }));
        }

        /// <summary>
        /// 相机重连成功（从掉线恢复）。
        ///
        /// 必须清理触发状态：
        ///   掉线时可能有一次触发正处于"等帧"状态（_waitingForTrigger=true），
        ///   那次触发早已超时失败。
        ///   如果不清，重连后相机出的**第一帧**会被误判成"触发帧"，
        ///   导致这次本来无关的帧被拿去检测并写回一个错误的结果。
        /// </summary>
        private void CameraOnReconnected()
        {
            _waitingForTrigger = false;
            try { _triggerTimeoutTimer?.Stop(); } catch { }

            Log("[相机] 已恢复，触发状态已复位，可以正常触发", LogLevel.Ok);

            Dispatcher.BeginInvoke(new Action(() =>
            {
                SetWaitHintVisibility(true);   // 重新显示"等待 PLC 触发"
            }));
        }

        /// <summary>
        /// 手动重连相机（界面上"重连相机"按钮用）
        /// </summary>
        private void BtnReconnectCam_Click(object sender, RoutedEventArgs e)
        {
            Log("手动触发相机重连", LogLevel.Info);
            _camera?.RequestReconnect();
        }
        //=================渲染===============
        private void RenderFrame()
        {
            byte[] data;
            int w, h;
            lock (_frameLock)
            {
                if (!_hasNewFrame) return;
                data = _latestData;
                w = _lw;
                h = _lh;
                _hasNewFrame = false;
            }
            try
            {      //判断：当前的 WriteableBitmap 是不是和新帧的宽高匹配
                if (_wbImg == null || _wbImg.PixelWidth != w || _wbImg.PixelHeight != h)
                {
                    _wbImg = new WriteableBitmap(w, h, 96, 96, PixelFormats.Gray8, null);
                    ImgDisplay.Source = _wbImg;
                   // Log($"图像尺寸 {w}×{h}", LogLevel.Info);

                }
                _wbImg.WritePixels(new Int32Rect(0, 0, w, h), data, w, 0);
                Interlocked.Increment(ref _renderFrameCount);  //fps记录

                // ===== 新增：把处理结果画上去 =====
                DetectionResult res = null;
                lock (_resultLock)
                {
                    if (_hasNewResult) { res = _latestResult; _hasNewResult = false; }
                }
                if (res != null)
                {
                    DrawResult(res);
                }
            }
            catch { }

        }

        //=================新增：画检测结果===============
        /// <summary>在图像上画圆 + 显示直径</summary>
        private void DrawResult(DetectionResult res)
        {
            CanvasDraw.Children.Clear();

            // 用 Canvas 的尺寸（和 Image 在同一个 Grid 里，尺寸完全相同）
            double apW = CanvasDraw.ActualWidth;
            double apH = CanvasDraw.ActualHeight;
            if (apW <= 0 || apH <= 0) return;

            // Stretch=Uniform：图像等比缩放并居中，算出实际显示区域
            double imgAspect = (double)res.FrameW / res.FrameH;
            double boxAspect = apW / apH;

            double drawW, drawH;
            if (imgAspect > boxAspect)
            {
                // 图像更宽 → 以宽为准
                drawW = apW;
                drawH = apW / imgAspect;
            }
            else
            {
                // 图像更高 → 以高为准
                drawH = apH;
                drawW = apH * imgAspect;
            }

            // 图像在 Grid 里的左上角（居中留黑边）
            double originX = (apW - drawW) / 2;
            double originY = (apH - drawH) / 2;

            // 缩放比：图像像素 → 屏幕像素
            double scale = drawW / res.FrameW;

            if (!res.Found)
            {
                LblResult.Text = "未找到硬币";
                LblResult.Foreground = Brushes.OrangeRed;
                return;
            }

            // 圆心和半径换算到屏幕坐标
            double sx = originX + res.Cx * scale;
            double sy = originY + res.Cy * scale;
            double sr = res.R * scale;

            // 画圆
            var circle = new System.Windows.Shapes.Ellipse
            {
                Width = sr * 2,
                Height = sr * 2,
                Stroke = Brushes.LimeGreen,
                StrokeThickness = 3
            };
            Canvas.SetLeft(circle, sx - sr);
            Canvas.SetTop(circle, sy - sr);
            CanvasDraw.Children.Add(circle);

            // 画圆心十字
            var hLine = new System.Windows.Shapes.Line
            {
                X1 = sx - 15, Y1 = sy, X2 = sx + 15, Y2 = sy,
                Stroke = Brushes.DeepSkyBlue, StrokeThickness = 2
            };
            var vLine = new System.Windows.Shapes.Line
            {
                X1 = sx, Y1 = sy - 15, X2 = sx, Y2 = sy + 15,
                Stroke = Brushes.DeepSkyBlue, StrokeThickness = 2
            };
            CanvasDraw.Children.Add(hLine);
            CanvasDraw.Children.Add(vLine);

            // 显示直径
            LblResult.Text = $"⌀ {res.DiamMm:F2} mm";
            LblResult.Foreground = res.DiamMm >= 24.9 && res.DiamMm <= 25.1
                ? Brushes.LimeGreen
                : Brushes.OrangeRed;
        }

        //=================新增：图像处理线程===============
        /// <summary>启动处理线程</summary>
        private void StartProcessor()
        {
            if (_processQueue != null) return;   // 已经在跑

            _processQueue = new System.Collections.Concurrent.BlockingCollection<FrameData>(5);
            _processCts = new System.Threading.CancellationTokenSource();
            var token = _processCts.Token;

            Task.Run(() =>
            {
                Log("处理线程已启动", LogLevel.Ok);
                try
                {   //GetConsumingEnumerable()是BlockingCollection的方法，用来拿到一个供消费遍历的迭代器。
                    //① 从队列取数据
                    //② 没数据时【阻塞等待】（不占 CPU）
                    //③ 有数据时【自动唤醒】
                    //④ token 取消时【自动退出】
                    foreach (var frame in _processQueue.GetConsumingEnumerable(token))
                    {
                        // 这里是独立线程，算多久都不影响采集
                        var result = Detect(frame);

                        lock (_resultLock)
                        {
                            _latestResult = result;
                            _hasNewResult = true;
                        }

                        // ★ 如果这一帧是触发产生的，检测完立刻回写 PLC
                        //   用 frame.IsTriggered 而不是外部的 _waitingForTrigger，
                        //   因为队列里可能已排了多帧，靠全局标志分不清谁是谁
                        if (frame.IsTriggered)
                        {
                            CompleteTriggerForResult(result, frame.TriggerSeq);
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Log($"处理线程异常: {ex.Message}", LogLevel.Error);
                }
                Log("处理线程已退出", LogLevel.Info);
            }, token);
        }

        /// <summary>停止处理线程</summary>
        private void StopProcessor()
        {
            try
            {
                _processCts?.Cancel();
                //标记队列 “不再新增数据”。之后不能再 Add；队列里剩余帧消费完，GetConsumingEnumerable的 foreach 就正常退出。
                _processQueue?.CompleteAdding();
            }
            catch { }
            _processQueue = null;
            _processCts = null;
        }

        //=================Halcon 版找硬币===============
        /// <summary>
        /// 找硬币（Halcon 版）
        /// 手写版：大津法+泛洪+720射线+最小二乘 (~200行)
        /// Halcon：AutoThreshold+Connection+SelectShape+FitCircle (~40行，在 HalconCoinDetector 里)
        /// </summary>
        private DetectionResult Detect(FrameData frame)
        {
            var result = new DetectionResult
            {
                FrameW = frame.W,
                FrameH = frame.H,
                Found = false
            };

            try
            {
                var swDetect = System.Diagnostics.Stopwatch.StartNew();
                var (found, cx, cy, r, diamMm) = _halcon.Detect(frame.Data, frame.W, frame.H);
                swDetect.Stop();

                // 触发模式下每次都打印（用于节拍评估）；连续预览模式按 30 帧采样
                bool mustLog = frame.IsTriggered;

                if (!found)
                {
                    if (mustLog || ++_debugCount % 30 == 0)
                        Log($"[Halcon] 未找到硬币  (耗时 {_halcon.LastElapsedMs:F1}ms)", LogLevel.Warn);
                    return result;
                }

                result.Cx = cx;
                result.Cy = cy;
                result.R = r;
                result.DiamMm = diamMm;
                result.Found = true;

                if (mustLog || ++_debugCount % 30 == 0)
                {
                    Log($"[Halcon] 直径={diamMm:F3}mm  半径={r:F2}px  耗时={_halcon.LastElapsedMs:F1}ms", LogLevel.Info);

                    // 触发帧额外记录"处理线程总耗时"（含排空队列等待）
                    if (mustLog)
                        Log($"[节拍] 检测 {_halcon.LastElapsedMs:F1}ms", LogLevel.Info);
                }
            }
            catch (Exception ex)
            {
                Log($"[Halcon] {ex.Message}", LogLevel.Error);
            }

            return result;
        }

        //============================================================
        //  软触发：Modbus → 相机 → 检测 → Modbus
        //============================================================

        /// <summary>
        /// 启动 Modbus 从站。
        /// 端口和 UnitID 优先取自界面输入框，输入无效则回退到配置文件里的值。
        /// </summary>
        private void BtnStartServer_Click(object sender, RoutedEventArgs e)
        {
            if (_modbus != null) return;

            int port = _cfg.ModbusPort;
            if (int.TryParse(TxtPort.Text.Trim(), out int inputPort) && inputPort > 0 && inputPort <= 65535)
                port = inputPort;
            else
                Log($"界面端口无效({TxtPort.Text})，改用配置值 {_cfg.ModbusPort}", LogLevel.Warn);

            _modbus = new ModbusTcpServer(port, _cfg.UnitId);
            _modbus.OnLog += (msg, isErr) => Log(msg, isErr ? LogLevel.Error : LogLevel.Info);
            _modbus.OnClientChanged += ModbusClientChanged;
            _modbus.OnTrigger += ModbusTrigger;      // ★ 核心：PLC 触发进来
            _modbus.OnTriggerRejected += ModbusTriggerRejected;

            if (_modbus.Start())
            {
                BtnStartServer.IsEnabled = false;
                BtnStopServer.IsEnabled = true;
                TxtPort.IsEnabled = false;
                Log($"Modbus 从站监听 0.0.0.0:{port}，'TriggerMode=On + 软触发' 已就绪", LogLevel.Ok);
            }
            else
            {
                _modbus = null;
                Log("Modbus 从站启动失败", LogLevel.Error);
            }
        }

        private void BtnStopServer_Click(object sender, RoutedEventArgs e)
        {
            _modbus?.Dispose();
            _modbus = null;
            BtnStartServer.IsEnabled = true;
            BtnStopServer.IsEnabled = false;
            TxtPort.IsEnabled = true;
            EllClient.Fill = Brushes.Gray;
            LblClient.Text = "PLC 未连接";
            Log("Modbus 从站已停止", LogLevel.Info);
        }

        private void ModbusClientChanged(bool connected, string addr)
        {
            Log(connected ? $"PLC 已连接: {addr}" : $"PLC 已断开: {addr}",
                connected ? LogLevel.Ok : LogLevel.Warn);

            Dispatcher.BeginInvoke(new Action(() =>
            {
                EllClient.Fill = connected ? Brushes.LimeGreen : Brushes.Gray;
                LblClient.Text = connected ? $"PLC 已连接 {addr}" : "PLC 未连接";
            }));
        }

        /// <summary>
        /// ★ PLC 写 40001=1 时，在 Modbus 接收线程上触发。
        ///
        /// 这里绝对不能做耗时操作——耗时会让 Socket 收包线程卡住，
        /// PLC 后续的读结果请求就没人应答，节拍直接崩。
        /// 所以只做三件事：① 记状态 ② 发软触发命令 ③ 立即返回。
        /// </summary>
        private void ModbusTrigger(ushort seq)
        {
            Interlocked.Increment(ref _triggerCount);

            // 相机不可用（未连接 / 正在重连）→ 立刻给 PLC 回错误，别让它白等
            if (_camera == null || !_camera.IsReady)
            {
                string why = _camera == null ? "相机管理器未初始化"
                           : _camera.State == CameraManager.CameraState.Reconnecting ? "相机重连中"
                           : "相机未打开";
                Log($"收到触发 SEQ={seq}，但{why}", LogLevel.Warn);
                CompleteTrigger(ModbusProtocol.STATUS_ERROR, 0, seq);
                return;
            }

            // 记下"我在等一帧"，相机回调里会检查这个标志
            _triggerSeq = seq;
            _waitingForTrigger = true;
            _triggerStartWatch.Restart();   // ★ 开始计时：从收到触发到结果写回
            SetWaitHintVisibility(true);

            // ★ 软触发命令：让相机立刻曝光一次
            //   CameraManager 内部会处理"命令失败"的情况（累加失败计数，必要时触发重连）
            if (!_camera.SoftwareTrigger())
            {
                _waitingForTrigger = false;
                Log($"软触发失败（SEQ={seq}）", LogLevel.Error);
                CompleteTrigger(ModbusProtocol.STATUS_ERROR, 0, seq);
                return;
            }

            Log($"▶ 软触发 SEQ={seq}", LogLevel.Info);

            // 启动超时保护：超过配置时间没出帧，给 PLC 回"错误"，别让它死等
            StartTriggerTimeout(seq);
        }

        /// <summary>
        /// 触发超时：相机没出图（掉线、曝光异常、TriggerSource 设错）
        /// </summary>
        private void StartTriggerTimeout(ushort seq)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_triggerTimeoutTimer == null)
                {
                    _triggerTimeoutTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(_cfg.TriggerTimeoutMs) };
                    _triggerTimeoutTimer.Tick += (s, e) =>
                    {
                        _triggerTimeoutTimer.Stop();
                        if (!_waitingForTrigger) return;   // 已经出帧了，超时作废

                        _waitingForTrigger = false;
                        Log($"触发超时 {_cfg.TriggerTimeoutMs}ms 未出图（SEQ={_triggerSeq}）", LogLevel.Error);

                        // ★ 掉线的唯一可靠判据：发了触发但帧没来。
                        //   连续超时达到阈值，CameraManager 会自动启动重连。
                        _camera?.ReportFrameTimeout("触发后未出帧");

                        CompleteTrigger(ModbusProtocol.STATUS_ERROR, 0, _triggerSeq);
                    };
                }
                // 重新计时（每次触发都要重置）
                _triggerTimeoutTimer.Stop();
                _triggerTimeoutTimer.Start();
            }));
        }

        /// <summary>
        /// 处理线程检测完成后调用：把 DispatchResult 写回 Modbus 并解除忙状态
        /// </summary>
        private void CompleteTriggerForResult(DetectionResult r, ushort seq)
        {
            // 判定标准来自配置（AppConfig.json），换工件规格不用改代码
            double nominal = _cfg.NominalMm;
            double tol = _cfg.ToleranceMm;

            if (r == null || !r.Found)
            {
                // 没找到硬币 → 状态 3，直径写 0，并（按配置）存档失败图
                Log($"检测完成 SEQ={seq}：未找到硬币", LogLevel.Warn);
                ArchiveCurrentFrame(false, -1, seq);
                CompleteTrigger(ModbusProtocol.STATUS_NO_OBJECT, 0, seq);
                return;
            }

            bool ok = Math.Abs(r.DiamMm - nominal) <= tol;
            ushort status = ok ? ModbusProtocol.STATUS_OK : ModbusProtocol.STATUS_NG;

            Log($"检测完成 SEQ={seq}：{r.DiamMm:F3} mm → {(ok ? "OK" : "NG")}", ok ? LogLevel.Ok : LogLevel.Warn);

            // NG 时存档图像（排查问题最重要的资料）
            ArchiveCurrentFrame(ok, r.DiamMm, seq);

            CompleteTrigger(status, r.DiamMm, seq);
        }

        /// <summary>
        /// 按配置决定是否保存当前帧图像。
        ///
        /// 存档的时机在 CompleteTrigger 之前，这样文件名里的直径
        /// 就是这次判定的真实值，事后能和日志逐条对上。
        /// </summary>
        /// <param name="isOk">是否合格</param>
        /// <param name="diamMm">实测直径（-1 = 未找到）</param>
        /// <param name="seq">PLC 序列号</param>
        private void ArchiveCurrentFrame(bool isOk, double diamMm, ushort seq)
        {
            var arch = _archiver;
            if (arch == null) return;

            // 取当前帧数据（拿一份引用就够了，Halcon 的 write_image 会自己读）
            byte[] data;
            int w, h;
            lock (_frameLock)
            {
                data = _latestData;
                w = _lw;
                h = _lh;
            }
            if (data == null || w <= 0 || h <= 0) return;

            arch.SaveIfNeeded(isOk, diamMm, seq, path =>
            {
                // 用 Halcon 写图：先生成 HObject 再 write_image
                var handle = System.Runtime.InteropServices.GCHandle.Alloc(
                    data, System.Runtime.InteropServices.GCHandleType.Pinned);
                try
                {
                    HOperatorSet.GenImage1(out HalconDotNet.HObject img, "byte", w, h,
                        handle.AddrOfPinnedObject());
                    try
                    {
                        HalconDotNet.HOperatorSet.WriteImage(img, "bmp", 0, path);
                    }
                    finally
                    {
                        img.Dispose();
                    }
                }
                finally
                {
                    handle.Free();
                }
            });
        }

        /// <summary>
        /// 统一的"这次触发结束了"收尾：
        ///   ① 写 40002/40003/40005（状态 / 直径×100 / 完成标志=1）
        ///   ② 40001 触发位复位为 0（给下一次触发的上升沿做准备）
        ///   ③ 解除 _busy，允许 PLC 下一次触发
        /// 必须保证任何路径都走到这里，否则忙标记会永久锁死，PLC 再也触发不了。
        /// </summary>
        private void CompleteTrigger(ushort status, double diamMm, ushort seq)
        {
            // ★ 在写回之前停下计时：这是"从收到触发到结果就绪"的端到端耗时
            _triggerStartWatch.Stop();
            double e2eMs = _triggerStartWatch.Elapsed.TotalMilliseconds;

            var mb = _modbus;
            if (mb != null)
            {
                mb.SetResult(status, diamMm, done: true);   // 状态+直径+完成标志 原子写入
                mb.SetRegister(ModbusProtocol.REG_TRIGGER, 0);
                mb.EndTrigger();                            // ← 解除忙，缺这行就永久卡死
            }

            _waitingForTrigger = false;
            Interlocked.Increment(ref _resultCount);
            UpdateModbusStat();

            // ===== 本班统计 =====
            Interlocked.Increment(ref _statTotal);
            if (status == ModbusProtocol.STATUS_OK)
                Interlocked.Increment(ref _statOk);
            else
                Interlocked.Increment(ref _statNg);
            UpdateStatUi();

            // ===== 写数据库 =====
            // 传的是本次判定实际用到的参数（_cfg 里此刻的值），
            // 这样记录能还原"这次是按什么标准判的"。
            var db = _db;
            if (db != null && _cfg.EnableDatabase)
            {
                int diamReg = (int)Math.Round(diamMm * 100, MidpointRounding.AwayFromZero);
                db.WriteMeasure(
                    DateTime.Now,
                    seq,
                    status,
                    diamMm,
                    diamReg,
                    _cfg.NominalMm,
                    _cfg.ToleranceMm,
                    _recipes?.CurrentName ?? "",
                    _cfg.MmPerPixel,
                    e2eMs,
                    false);

                UpdateDbUi(db.IsAvailable ? "已连接" : "写入失败", db.IsAvailable);
            }

            // 节拍日志：SEQ / 端到端耗时 / 状态
            Log($"[节拍] SEQ={seq} 端到端 {e2eMs:F1}ms → {ModbusProtocol.StatusToString(status)}",
                status == ModbusProtocol.STATUS_OK ? LogLevel.Ok : LogLevel.Warn);

            // 界面右下角实时值
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LblLiveDiam.Text = diamMm > 0
                    ? $"{diamMm:F3} mm"
                    : ModbusProtocol.StatusToString(status);
                LblLiveElapsed.Text = $"{e2eMs:F0} ms";
            }));
        }
        /// <summary>
        /// 服务端报告"触发被拒"（上一次还在处理）
        /// </summary>
        private void ModbusTriggerRejected(ushort seq)
        {
            Interlocked.Increment(ref _busyRejectCount);
            UpdateModbusStat();
        }

        private void UpdateModbusStat()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LblModbusStat.Text = $"  触发 {Interlocked.Read(ref _triggerCount)}" +
                                     $" | 结果 {Interlocked.Read(ref _resultCount)}" +
                                     $" | 忙拒 {Interlocked.Read(ref _busyRejectCount)}";
            }));
        }

        /// <summary>
        /// 更新底部"等待触发"提示的显示状态
        /// </summary>
        private void SetWaitHintVisibility(bool visible)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                BdWaitTrigger.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }));
        }





        private async void BtnOpen_Click(object sender, RoutedEventArgs e)
        {  BtnOpen.IsEnabled = false;
            bool ok = await Task.Run(() => OpenCamera());
            try
            {
                if (!ok)
                {
                    BtnOpen.IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                Log($"打开异常: {ex.Message}", LogLevel.Error);
                BtnOpen.IsEnabled = true;
            }
        }
        /// <summary>
        /// 关闭相机（用户点"关闭相机"按钮）。
        ///
        /// 顺序很重要：
        ///   ① 先停处理线程（不然它还在消费队列）
        ///   ② 清掉触发状态（否则下次开相机时第一帧会被误当成触发帧）
        ///   ③ 解除 Modbus 忙锁（否则 PLC 永久触发不了）
        ///   ④ 关相机 + 反初始化 SDK
        /// </summary>
        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            BtnOpen.IsEnabled = true;
            Log("正在关闭相机…", LogLevel.Info);

            StopProcessor();

            // 清触发状态
            _waitingForTrigger = false;
            try { _triggerTimeoutTimer?.Stop(); } catch { }
            // 关闭时如果还有触发在处理中，必须解除忙锁
            _modbus?.EndTrigger();
            SetWaitHintVisibility(false);

            CanvasDraw.Children.Clear();
            LblResult.Text = "";

            // 关闭相机（CameraManager 内部会停止取流、关设备、反初始化 SDK）
            try
            {
                _camera?.Disconnect();
            }
            catch (Exception ex)
            {
                Log($"相机关闭异常: {ex.Message}", LogLevel.Error);
            }

            lock (_frameLock)
            {
                _hasNewFrame = false;
                _latestData = null;
            }

            Log("相机已关闭", LogLevel.Info);
        }

        /// <summary>
        /// 窗口关闭时的清理（#1 的核心）。
        ///
        /// 不做这件事的后果：
        ///   Modbus 的 TcpListener 还占着 502 端口 → 下次启动报"端口被占用"
        ///   相机设备没释放 → 重启后报 0x80000203，要拔插网线才行
        ///
        /// 清理顺序：先停外部依赖（Modbus/相机），最后关日志
        /// </summary>
        protected override void OnClosed(EventArgs e)
        {
            Log("程序即将退出，正在释放资源…", LogLevel.Info);

            try { _statTimer?.Stop(); } catch { }
            try { _renderFrameTimer?.Stop(); } catch { }
            try { _triggerTimeoutTimer?.Stop(); } catch { }

            // 停止处理线程
            try { StopProcessor(); } catch { }

            // 停 Modbus 从站（释放 502 端口）
            try
            {
                _modbus?.Dispose();
                _modbus = null;
            }
            catch (Exception ex) { _fileLogger?.Error($"释放 Modbus 失败: {ex.Message}"); }

            // 关相机（释放设备）
            try { _camera?.Dispose(); } catch (Exception ex) { _fileLogger?.Error($"释放相机失败: {ex.Message}"); }

            // 最后关日志文件
            try { _fileLogger?.Info("======================== 程序退出 ========================"); } catch { }
            try { _fileLogger?.Dispose(); } catch { }

            base.OnClosed(e);
        }

        private void BtnClearLog_Click(object sender, RoutedEventArgs e)
        {
            ListLog.Items.Clear();
            Log("日志已清空", LogLevel.Info);
        }
    }
}
