using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MvCameraControl;

namespace Camerasample
{
    /// <summary>
    /// 相机管理器（连接、取流、掉线检测、自动重连）
    ///
    /// 为什么要独立出来：
    ///   原来相机的开关逻辑散在 MainWindow 里，
    ///   加上重连之后状态会变得复杂（连接中/已连接/重连中/已断开），
    ///   集中到一个类里，MainWindow 只管"我要一帧"。
    ///
    /// 重连策略：被动触发
    ///   不是定时去 ping 相机，而是"连续 N 次取帧/软触发失败"才认为掉线。
    ///   原因：偶发的网络抖动、单帧丢失是正常的，
    ///         每次都重连会让产线频繁中断。
    ///   连续失败次数由 AppConfig.ReconnectFailThreshold 控制（默认 3 次）。
    ///
    /// 重连延迟：指数退避
    ///   第 1 次 500ms，第 2 次 1000ms，第 3 次 2000ms …… 上限 MaxDelayMs。
    ///   原因：如果相机是没通电/网线断了，快速重试只会把日志刷满、CPU 打满。
    ///
    /// 相机状态机：
    ///   Disconnected ──Connect()──> Connected
    ///        ^                          │
    ///        │                    连续失败 N 次
    ///        │                          ▼
    ///        └────重连失败──── Reconnecting ──重连成功──> Connected
    /// </summary>
    public class CameraManager : IDisposable
    {
        // ============================================================
        //  相机状态
        // ============================================================

        /// <summary>相机当前状态</summary>
        public enum CameraState
        {
            /// <summary>未连接（还没调用 Connect，或主动断开）</summary>
            Disconnected,
            /// <summary>连接中（正在枚举/打开/取流）</summary>
            Connecting,
            /// <summary>已连接，正常取流</summary>
            Connected,
            /// <summary>已判定掉线，正在自动重连</summary>
            Reconnecting
        }

        // ============================================================
        //  字段
        // ============================================================

        /// <summary>海康设备对象。所有相机操作都通过它</summary>
        private IDevice _device;

        /// <summary>当前状态（volatile：多线程读写）</summary>
        private volatile CameraState _state = CameraState.Disconnected;

        /// <summary>连续失败次数。成功一帧就清零</summary>
        private int _consecutiveFailures;

        /// <summary>重连尝试次数（用于指数退避计算）</summary>
        private int _reconnectAttempt;

        /// <summary>SDK 是否已初始化（Initialize/Finalize 要配对，用计数防止重复）</summary>
        private bool _sdkInited;

        /// <summary>保护 Connect/Disconnect 不被并发调用</summary>
        private readonly object _connLock = new object();

        /// <summary>串行化重连流程，防止多次触发同时重连</summary>
        private readonly SemaphoreSlim _reconnectGate = new SemaphoreSlim(1, 1);

        /// <summary>是否已释放（避免释放后再操作相机）</summary>
        private volatile bool _disposed;

        /// <summary>配置引用（应用启动后设置）</summary>
        private readonly AppConfig _cfg;

        // ============================================================
        //  事件
        // ============================================================

        /// <summary>相机出帧。参数：(像素数据, 宽, 高, 是否触发帧)</summary>
        public event Action<byte[], int, int> OnFrame;

        /// <summary>状态变化。参数：(新状态, 说明)</summary>
        public event Action<CameraState, string> OnStateChanged;

        /// <summary>
        /// 相机从掉线/重连中恢复成"已连接"时触发。
        /// 外部应在这里清掉与相机相关的临时状态（比如"正在等触发帧"的标志）。
        /// 正常首次 Connect 时不触发（只从 Reconnecting 恢复时才触发）。
        /// </summary>
        public event Action OnReconnected;

        /// <summary>日志。参数：(消息, 是否错误)</summary>
        public event Action<string, bool> OnLog;

        // ============================================================
        //  属性
        // ============================================================

        /// <summary>当前状态</summary>
        public CameraState State => _state;

        /// <summary>是否处于可用状态（Connected 才算可用；Reconnecting 期间不接受触发）</summary>
        public bool IsReady => _state == CameraState.Connected && _device != null;

        /// <summary>相机型号（用于日志）</summary>
        public string ModelName { get; private set; } = "";

        /// <summary>相机序列号（用于日志）</summary>
        public string SerialNumber { get; private set; } = "";

        // ============================================================
        //  构造
        // ============================================================

        public CameraManager(AppConfig cfg)
        {
            _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
        }

        // ============================================================
        //  连接
        // ============================================================

        /// <summary>
        /// 打开相机并开始取流。
        /// 这个方法会阻塞（枚举+打开+配置约 1~3 秒），不要在 UI 线程直接调用。
        /// </summary>
        /// <returns>是否成功</returns>
        public bool Connect()
        {
            lock (_connLock)
            {
                if (_disposed) return false;
                if (_state == CameraState.Connected && _device != null) return true;

                // 记下进入时的状态：只有"从重连中恢复"才通知 OnReconnected，
                // 首次手动打开相机不应该触发（否则会多清一次状态，虽无害但不干净）
                bool wasReconnecting = _state == CameraState.Reconnecting;

                SetState(CameraState.Connecting, "正在连接相机");

                try
                {
                    // ① SDK 初始化（只需一次）
                    if (!_sdkInited)
                    {
                        SDKSystem.Initialize();
                        _sdkInited = true;
                        Log("相机 SDK 初始化完成", false);
                    }

                    // ② 枚举设备
                    int ret = DeviceEnumerator.EnumDevices(
                        DeviceTLayerType.MvGigEDevice | DeviceTLayerType.MvUsbDevice,
                        out List<IDeviceInfo> list);

                    if (ret != MvError.MV_OK)
                    {
                        Log($"枚举相机失败，错误码 0x{ret:X}", true);
                        SetFailState(wasReconnecting, "枚举失败");
                        return false;
                    }

                    if (list == null || list.Count == 0)
                    {
                        Log("未找到相机，请检查网线和供电", true);
                        SetFailState(wasReconnecting, "未找到相机");
                        return false;
                    }

                    var info = list[0];
                    ModelName = info.ModelName;
                    SerialNumber = info.SerialNumber;
                    Log($"找到相机: {ModelName}  SN:{SerialNumber}", false);

                    // ③ 创建并打开
                    //
                    // ★ 打开失败自动重试 2 次。
                    //   海康相机有个已知怪问题：程序被强制杀掉（任务管理器结束进程）后，
                    //   相机端的连接锁不会立即释放，下一次 Open() 会返回
                    //   0x80000203（MV_E_ACCESS_DENIED 类错误）。
                    //   这个锁通常几百毫秒后自己过期，再试一次就能打开，
                    //   不需要拔插网线。
                    //
                    //   重试对其它错误也无害：如果真的打不开（相机没通电），
                    //   两次重试只是多花约 1 秒，然后照常失败。
                    const int maxOpenRetry = 2;
                    int openRet = MvError.MV_OK;

                    for (int attemptOpen = 0; attemptOpen <= maxOpenRetry; attemptOpen++)
                    {
                        _device = DeviceFactory.CreateDevice(info);
                        openRet = _device.Open();

                        if (openRet == MvError.MV_OK) break;

                        Log($"打开相机失败（第 {attemptOpen + 1} 次），错误码 0x{openRet:X}", true);
                        SafeDisposeDevice();

                        // 还有重试机会就等一会儿再来
                        if (attemptOpen < maxOpenRetry)
                        {
                            int wait = 500 * (attemptOpen + 1);
                            Log($"疑似残留连接锁，{wait}ms 后重试…", false);
                            System.Threading.Thread.Sleep(wait);

                            // 重新枚举：设备句柄可能已失效
                            if (DeviceEnumerator.EnumDevices(
                                    DeviceTLayerType.MvGigEDevice | DeviceTLayerType.MvUsbDevice,
                                    out List<IDeviceInfo> retryList) == MvError.MV_OK
                                && retryList != null && retryList.Count > 0)
                            {
                                info = retryList[0];
                            }
                        }
                    }

                    if (openRet != MvError.MV_OK)
                    {
                        Log($"打开相机最终失败，错误码 0x{openRet:X}（请检查是否被 MVS 占用，或拔插网线）", true);
                        SafeDisposeDevice();
                        SetFailState(wasReconnecting, "打开失败");
                        return false;
                    }

                    // ④ GigE 相机设置最优包大小（减少丢包）
                    if (_device is IGigEDevice gige)
                    {
                        gige.GetOptimalPacketSize(out int packetSize);
                        _device.Parameters.SetIntValue("GevSCPSPacketSize", (uint)packetSize);
                        Log($"GigE 包大小 {packetSize}", false);
                    }
                    else if (_device is IUSBDevice)
                    {
                        Log("USB 相机", false);
                    }

                    Log("相机已打开", false);

                    // ⑤ 应用参数
                    ApplyParameters();

                    // ⑥ 取流
                    _device.StreamGrabber.SetImageNodeNum((uint)_cfg.ImageNodeNum);
                    _device.StreamGrabber.FrameGrabedEvent += OnFrameGrabed;

                    ret = _device.StreamGrabber.StartGrabbing();
                    if (ret != MvError.MV_OK)
                    {
                        Log($"取流失败，错误码 0x{ret:X}", true);
                        SafeDisposeDevice();
                        SetFailState(wasReconnecting, "取流失败");
                        return false;
                    }

                    // 连接成功：清零失败计数和重连计数
                    Interlocked.Exchange(ref _consecutiveFailures, 0);
                    _reconnectAttempt = 0;

                    // ★ 通知外部"已恢复"（只在从重连中恢复时）。
                    //   MainWindow 收到这个事件后会清掉 _waitingForTrigger，
                    //   否则重连成功后第一帧可能被误当成"触发帧"处理，
                    //   而那次触发早就超时了。
                    if (wasReconnecting)
                        OnReconnected?.Invoke();

                    SetState(CameraState.Connected, "相机就绪");
                    Log("相机就绪，开始采集", false);
                    return true;
                }
                catch (Exception ex)
                {
                    Log($"连接相机异常: {ex.Message}", true);
                    SafeDisposeDevice();
                    SetFailState(wasReconnecting, "连接异常");
                    return false;
                }
            }
        }

        /// <summary>
        /// 应用相机参数（曝光、增益、像素格式、软触发）
        /// </summary>
        private void ApplyParameters()
        {
            var p = _device.Parameters;

            p.SetEnumValueByString("ExposureAuto", "Off");
            p.SetFloatValue("ExposureTime", _cfg.ExposureUs);
            p.SetEnumValueByString("GainAuto", "Off");
            p.SetFloatValue("Gain", _cfg.Gain);
            p.SetEnumValueByString("PixelFormat", "Mono8");
            p.SetBoolValue("GammaEnable", false);

            // 软触发：相机不再自己出图，只有收到 TriggerSoftware 才曝光一次
            //   顺序很重要：必须先置 TriggerMode=On，再设 TriggerSource
            p.SetEnumValueByString("TriggerMode", "On");
            p.SetEnumValueByString("TriggerSource", "Software");

            // 软触发模式下关掉帧率限制，避免固件因帧率上限丢弃触发
            p.SetBoolValue("AcquisitionFrameRateEnable", false);

            Log($"参数已应用: 曝光 {_cfg.ExposureUs}μs / 增益 {_cfg.Gain} / Mono8 / 软触发", false);
        }

        /// <summary>
        /// 运行中修改曝光时间（配方切换时调用）。
        ///
        /// 为什么不用重新打开相机：
        ///   ExposureTime 是 GenICam 的 Float 参数，相机取流状态下也能改，
        ///   改完下一帧立刻生效，不需要停流/重连。
        ///   只有 TriggerMode、PixelFormat 这类"结构性"参数才需要重新配置。
        ///
        /// 失败不抛异常：改曝光失败不该让产线停下来，
        /// 记日志提示"需要手动重开相机"即可。
        /// </summary>
        /// <param name="exposureUs">新曝光时间（微秒）</param>
        /// <returns>是否成功</returns>
        public bool SetExposure(float exposureUs)
        {
            var dev = _device;
            if (dev == null || _state != CameraState.Connected)
            {
                Log($"[相机] 改曝光跳过：相机未就绪（目标 {exposureUs}μs）", false);
                return false;
            }

            try
            {
                dev.Parameters.SetFloatValue("ExposureTime", exposureUs);

                // 读回确认：有些参数会被相机自动钳位到有效范围
                dev.Parameters.GetFloatValue("ExposureTime", out IFloatValue actual);
                float real = actual.CurValue;

                if (Math.Abs(real - exposureUs) > 1.0f)
                    Log($"[相机] 曝光已改为 {real}μs（请求 {exposureUs}μs，相机做了钳位）", false);
                else
                    Log($"[相机] 曝光已改为 {real}μs", false);

                return true;
            }
            catch (Exception ex)
            {
                Log($"[相机] 改曝光失败: {ex.Message}（需要重新打开相机才生效）", true);
                return false;
            }
        }

        // ============================================================
        //  断开
        // ============================================================

        /// <summary>
        /// 主动关闭相机（用户点"关闭相机"时调用）。
        /// 会停止自动重连。
        /// </summary>
        public void Disconnect()
        {
            lock (_connLock)
            {
                Log("正在关闭相机", false);
                SafeDisposeDevice();
                SetState(CameraState.Disconnected, "已主动断开");
            }
        }

        /// <summary>
        /// 安全地停止取流并释放设备。任何异常都不抛出。
        /// </summary>
        private void SafeDisposeDevice()
        {
            var dev = _device;
            _device = null;

            if (dev == null) return;

            try { dev.StreamGrabber.FrameGrabedEvent -= OnFrameGrabed; } catch { }
            try { dev.StreamGrabber.StopGrabbing(); } catch { }
            try { dev.Close(); } catch { }
            try { dev.Dispose(); } catch { }
        }

        // ============================================================
        //  软触发
        // ============================================================

        /// <summary>
        /// 发一次软触发命令，让相机曝光一次。
        ///
        /// ★ 命令在后台线程执行，本方法立即返回。
        ///   原因：实测断网时 SetCommandValue 会阻塞 2 秒以上，
        ///   如果在 Modbus 收包线程上同步调用，会把 PLC 的读请求全部堵住。
        ///
        /// ★ 本方法返回值只代表"命令已投递"，不代表相机真的出图。
        ///   掉线判断请看 ReportFrameTimeout（帧没来才是真掉线）。
        /// </summary>
        /// <returns>相机对象是否存在（不代表出图成功）</returns>
        public bool SoftwareTrigger()
        {
            var dev = _device;
            if (dev == null)
            {
                NoteFailure("软触发失败：相机未打开");
                return false;
            }

            // 丢到线程池执行，不让调用方等待
            Task.Run(() =>
            {
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    dev.Parameters.SetCommandValue("TriggerSoftware");
                    sw.Stop();

                    // 命令执行耗时正常应该在几毫秒内。
                    // 如果超过 500ms，说明相机响应迟钝（掉线前兆 / 网络拥塞），记下来便于排查
                    if (sw.ElapsedMilliseconds > 500)
                        Log($"[相机] 软触发命令耗时异常 {sw.ElapsedMilliseconds}ms", true);
                }
                catch (Exception ex)
                {
                    // 命令抛异常说明设备对象已经坏了，这是明确的掉线信号
                    NoteFailure($"软触发异常: {ex.Message}");
                }
            });

            return true;
        }

        // ============================================================
        //  相机回调
        // ============================================================

        /// <summary>
        /// SDK 取流回调（运行在海康的取流线程上）。
        ///
        /// ⚠ 这里绝对不能做耗时操作：
        ///   卡住这个线程会导致后续帧全部积压在相机的接收缓冲区里，
        ///   最终缓冲撑爆、相机丢帧甚至断开。
        ///   所以这里只做"深拷贝 + 抛事件"，检测放到别的线程。
        /// </summary>
        private void OnFrameGrabed(object sender, FrameGrabbedEventArgs e)
        {
            try
            {
                var img = e.FrameOut?.Image;
                if (img == null) return;

                int w = (int)img.Width;
                int h = (int)img.Height;
                int size = (int)img.ImageSize;
                if (w <= 0 || h <= 0 || size <= 0) return;

                // 深拷贝：SDK 的缓冲区在回调返回后就会被复用，必须拷出来
                var data = new byte[size];
                System.Runtime.InteropServices.Marshal.Copy(img.PixelDataPtr, data, 0, size);

                // 收到帧说明相机是活的：清零失败计数
                Interlocked.Exchange(ref _consecutiveFailures, 0);

                OnFrame?.Invoke(data, w, h);
            }
            catch
            {
                // 回调里的异常不能抛回 SDK，否则可能导致取流线程崩溃
            }
        }

        // ============================================================
        //  掉线检测与重连（被动）
        // ============================================================

        /// <summary>
        /// 报告一次"触发后没等到帧"。
        ///
        /// ★ 这是掉线检测的【唯一正确入口】。
        ///
        /// 为什么不能用"软触发命令失败"来判断掉线：
        ///   实测拔掉网线后，SetCommandValue("TriggerSoftware") 仍然成功返回
        ///   （SDK 只是把命令写进 GenICam 寄存器，网络断了它并不知道），
        ///   所以"命令成功"不代表"相机活着"。
        ///
        /// 唯一可靠的判据是：发了触发，但帧没来。
        /// 因此调用方（MainWindow 的触发超时逻辑）必须在这里报告。
        /// </summary>
        /// <param name="reason">失败原因（写进日志）</param>
        public void ReportFrameTimeout(string reason)
        {
            NoteFailure(reason);
        }

        /// <summary>
        /// 记录一次失败。
        /// 连续失败达到阈值时，异步启动重连（不阻塞调用方）。
        /// </summary>
        /// <param name="reason">失败原因（写进日志）</param>
        private void NoteFailure(string reason)
        {
            if (_disposed) return;
            if (_state == CameraState.Reconnecting) return;   // 已经在重连，不必重复计数

            int fails = Interlocked.Increment(ref _consecutiveFailures);

            if (fails >= _cfg.ReconnectFailThreshold)
            {
                Log($"{reason}（连续失败 {fails} 次，触发重连）", true);
                // 不在当前线程做重连（可能是 Socket 线程或 UI 线程）
                Task.Run(() => ReconnectLoop());
            }
            else
            {
                Log($"{reason}（连续失败 {fails}/{_cfg.ReconnectFailThreshold}）", true);
            }
        }

        /// <summary>
        /// 重连循环：指数退避重试，直到成功或用户主动关闭。
        /// </summary>
        private async Task ReconnectLoop()
        {
            // 同一时刻只允许一个重连流程
            if (!await _reconnectGate.WaitAsync(0)) return;

            try
            {
                if (_disposed || _state == CameraState.Reconnecting) return;

                SetState(CameraState.Reconnecting, "相机掉线，自动重连中");
                Log("=== 开始自动重连 ===", true);

                _reconnectAttempt = 0;

                while (!_disposed && _state == CameraState.Reconnecting)
                {
                    _reconnectAttempt++;

                    // 先把本次尝试的序号存下来。
                    // ⚠ 不能直接用字段 _reconnectAttempt 打日志：
                    //   Connect() 成功后会把它清零（表示"已恢复，计数归零"），
                    //   之后再去读就会打出"第 0 次尝试"。
                    int attempt = _reconnectAttempt;

                    // 指数退避：500, 1000, 2000, 4000 …… 封顶 MaxDelayMs
                    int delay = _cfg.ReconnectDelayMs * (1 << Math.Min(attempt - 1, 5));
                    if (delay > _cfg.ReconnectMaxDelayMs) delay = _cfg.ReconnectMaxDelayMs;

                    Log($"第 {attempt} 次重连尝试（{delay}ms 后）", false);
                    await Task.Delay(delay);

                    if (_disposed || _state != CameraState.Reconnecting) return;

                    // 先把残留的设备释放干净（掉线时资源可能已失效）
                    SafeDisposeDevice();

                    // ★ 注意：这里【不能】把 _state 改成 Disconnected。
                    //   Connect() 靠"进入时状态是否为 Reconnecting"来判断
                    //   要不要发 OnReconnected 事件。
                    //   Connect() 内部自己会设成 Connecting。
                    if (Connect())
                    {
                        Log($"=== 重连成功（第 {attempt} 次尝试）===", false);
                        return;
                    }

                    // 失败：Connect() 内部已通过 SetFailState 把状态保持在 Reconnecting，
                    // 这里再声明一次是为了日志里能记录"第几次失败"。
                    SetState(CameraState.Reconnecting, $"重连失败，第 {attempt} 次");
                }
            }
            finally
            {
                _reconnectGate.Release();
            }
        }

        /// <summary>
        /// 手动触发一次重连（界面上的"重连相机"按钮用）
        /// </summary>
        public void RequestReconnect()
        {
            if (_state == CameraState.Reconnecting) return;
            Interlocked.Exchange(ref _consecutiveFailures, _cfg.ReconnectFailThreshold);
            Task.Run(() => ReconnectLoop());
        }

        // ============================================================
        //  辅助
        // ============================================================

        /// <summary>设置状态并通知外部</summary>
        private void SetState(CameraState st, string msg)
        {
            _state = st;
            try { OnStateChanged?.Invoke(st, msg); } catch { }
        }

        /// <summary>
        /// 连接失败时设置状态。
        ///
        /// 为什么不能统一设成 Disconnected：
        ///   ReconnectLoop 的 while 条件依赖 _state == Reconnecting。
        ///   如果重连过程中某次尝试失败就把状态改成 Disconnected，
        ///   循环会认为"重连流程结束"而直接退出，重连就断了。
        ///
        ///   所以：手动打开相机失败 → Disconnected（用户要能看到"没开成"）
        ///         重连中某次尝试失败 → 保持 Reconnecting（继续下一轮）
        /// </summary>
        private void SetFailState(bool wasReconnecting, string msg)
        {
            if (wasReconnecting)
                SetState(CameraState.Reconnecting, msg);
            else
                SetState(CameraState.Disconnected, msg);
        }

        /// <summary>输出日志</summary>
        private void Log(string msg, bool isError)
        {
            try { OnLog?.Invoke(msg, isError); } catch { }
        }

        /// <summary>释放：先关相机，再反初始化 SDK</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            lock (_connLock)
            {
                SafeDisposeDevice();

                if (_sdkInited)
                {
                    try { SDKSystem.Finalize(); } catch { }
                    _sdkInited = false;
                }
            }
        }
    }
}
