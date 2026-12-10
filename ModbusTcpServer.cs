using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Camerasample
{
    /// <summary>
    /// Modbus TCP 服务端（上位机当从站）
    ///
    /// 寄存器映射（保持寄存器 4xxxx）：
    ///   40001  REG_TRIGGER   触发标志      PLC 写 1 → 触发检测
    ///   40002  REG_STATUS    结果状态      上位机写 0=忙 1=OK 2=NG 3=未找到 4=错误
    ///   40003  REG_DIAM_X100 直径 ×100     上位机写（2512 = 25.12mm）
    ///   40004  REG_SEQ       序列号        PLC 写
    ///   40005  REG_DONE      完成标志      上位机写 1，PLC 读完自己清 0
    ///
    /// 与 TcpBinaryDemo 原版的区别：
    ///   ① 触发不再同步执行检测。OnTrigger 只"通知"，由外部决定怎么处理；
    ///      Socket 收包线程立刻返回，可以继续响应 PLC 的读请求。
    ///   ② 加了"忙"保护：上一次触发还没出结果又来触发 → 返回异常码 0x06，
    ///      而不是静默丢弃（PLC 能明确知道这次没被受理）。
    /// </summary>
    public class ModbusTcpServer : IDisposable
    {
        // ===== 事件 =====
        /// <summary>收到触发。参数 = 序列号（PLC 写入的 40004）。在 Socket 线程上触发，别做耗时操作。</summary>
        public event Action<ushort> OnTrigger;
        /// <summary>触发被拒绝（上一次还没处理完）。参数 = 被拒的序列号。在 Socket 线程上触发。</summary>
        public event Action<ushort> OnTriggerRejected;
        public event Action<bool, string> OnClientChanged;
        public event Action<string, bool> OnLog;
        public event Action<ModbusProtocol.ModbusFrame> OnFrameReceived;

        // ===== 状态 =====
        private TcpListener _listener;
        private TcpClient _client;
        private NetworkStream _stream;
        private CancellationTokenSource _cts;
        private volatile bool _running;
        private readonly object _sendLock = new object();
        private readonly int _port;
        private readonly byte _unitId;

        // ===== 接收缓冲区（处理粘包/拆包）=====
        private readonly List<byte> _recvBuffer = new List<byte>(4096);

        // ===== 保持寄存器（100 个，0x0000~0x0063）=====
        private readonly ushort[] _holdingRegs = new ushort[100];
        private readonly object _regLock = new object();

        // ===== 忙标记：上一次触发还没出结果 =====
        // 用 int + Interlocked 而不是 volatile bool：
        //   "先检查再置位" 是两步操作，多线程下会互相踩。
        //   Interlocked.CompareExchange 把这两步合成一个原子操作。
        private int _busyField;

        public bool IsClientConnected => _client?.Connected == true;
        public string ClientAddress { get; private set; } = "";
        public bool IsBusy => Volatile.Read(ref _busyField) != 0;

        public ModbusTcpServer(int port, byte unitId = 1)
        {
            _port = port;
            _unitId = unitId;
        }

        // ==================== 寄存器访问 ====================
        public void SetRegister(ushort addr, ushort value)
        {
            lock (_regLock)
            {
                if (addr < _holdingRegs.Length)
                    _holdingRegs[addr] = value;
            }
        }

        public ushort GetRegister(ushort addr)
        {
            lock (_regLock)
            {
                return addr < _holdingRegs.Length ? _holdingRegs[addr] : (ushort)0;
            }
        }

        /// <summary>
        /// 一次性写入检测结果（状态 + 直径 + 完成标志），原子操作。
        /// PLC 只读 40002~40005 就能拿到一整份结果，不会读到"状态是新的、直径是旧的"。
        /// </summary>
        public void SetResult(ushort status, double diamMm, bool done = true)
        {
            ushort diam = ModbusProtocol.DiamMmToReg(diamMm);
            lock (_regLock)
            {
                _holdingRegs[ModbusProtocol.REG_STATUS]    = status;
                _holdingRegs[ModbusProtocol.REG_DIAM_X100] = diam;
                _holdingRegs[ModbusProtocol.REG_DONE]      = done ? (ushort)1 : (ushort)0;
            }
        }

        /// <summary>
        /// 接管一次触发：尝试把 _busy 从 false 改成 true。
        /// 成功 = 这次触发由你处理；失败 = 上一次还没处理完，应该拒绝。
        /// 用 Interlocked 比较交换，保证多线程下只有一个能拿到。
        /// </summary>
        public bool TryBeginTrigger()
        {
            return Interlocked.CompareExchange(ref _busyField, 1, 0) == 0;
        }

        /// <summary>结束一次触发，允许下一次触发进来。</summary>
        public void EndTrigger()
        {
            Interlocked.Exchange(ref _busyField, 0);
        }

        // ==================== 启动/停止 ====================
        public bool Start()
        {
            if (_running) return true;
            try
            {
                _listener = new TcpListener(IPAddress.Any, _port);
                _listener.Start();
                _running = true;
                _cts = new CancellationTokenSource();
                Log($"Modbus TCP 服务端已启动，端口 {_port}，UnitID={_unitId}", false);
                Task.Run(() => AcceptLoop(_cts.Token));
                return true;
            }
            catch (Exception ex)
            {
                Log($"启动失败: {ex.Message}", true);
                return false;
            }
        }

        public void Stop()
        {
            _running = false;
            try { _cts?.Cancel(); } catch { }
            DisconnectClient();
            try { _listener?.Stop(); } catch { }
            _listener = null;
            Log("服务端已停止", false);
        }

        // ==================== 接受连接 ====================
        private async Task AcceptLoop(CancellationToken token)
        {
            while (_running && !token.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    var addr = client.Client.RemoteEndPoint?.ToString() ?? "?";
                    if (_client != null) DisconnectClient();
                    SetupClient(client, addr);
                }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex)
                {
                    if (_running) Log($"接受连接异常: {ex.Message}", true);
                    await Task.Delay(300);
                }
            }
        }

        private void SetupClient(TcpClient client, string addr)
        {
            _client = client;
            ClientAddress = addr;
            _stream = client.GetStream();
            lock (_recvBuffer) _recvBuffer.Clear();
            Log($"客户端已连接: {addr}", false);
            OnClientChanged?.Invoke(true, addr);
            Task.Run(() => ReceiveLoop(_cts.Token));
        }

        // ==================== 接收循环 ====================
        private async Task ReceiveLoop(CancellationToken token)
        {
            var chunk = new byte[4096];
            try
            {
                while (_running && _client?.Connected == true && !token.IsCancellationRequested)
                {
                    int n;
                    try { n = await _stream.ReadAsync(chunk, 0, chunk.Length, token); }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }
                    catch (System.IO.IOException) { break; }

                    if (n <= 0) break;

                    Log($"收到 {n} 字节: {ModbusProtocol.ToHex(chunk, Math.Min(n, 20))}{(n > 20 ? " ..." : "")}", false);

                    lock (_recvBuffer)
                        for (int i = 0; i < n; i++)
                            _recvBuffer.Add(chunk[i]);

                    ParseBuffer();
                }
            }
            catch (Exception ex) { Log($"接收异常: {ex.Message}", true); }
            finally { DisconnectClient(); }
        }

        // ==================== 解析缓冲区 ====================
        private void ParseBuffer()
        {
            while (true)
            {
                int frameLen;
                ModbusProtocol.ModbusFrame frame;

                lock (_recvBuffer)
                {
                    if (!ModbusProtocol.TryParseFrame(_recvBuffer, out frameLen, out frame))
                    {
                        // 缓冲区有数据但长度字段明显非法 → 清空防止死锁
                        if (_recvBuffer.Count >= ModbusProtocol.MBAP_SIZE)
                        {
                            ushort len = (ushort)((_recvBuffer[4] << 8) | _recvBuffer[5]);
                            if (len < 2 || len > 260)
                            {
                                Log($"长度字段非法({len})，清空缓冲区", true);
                                _recvBuffer.Clear();
                            }
                        }
                        return;
                    }

                    _recvBuffer.RemoveRange(0, frameLen);
                }

                Log($"✓ 解析: {frame}  数据: {ModbusProtocol.ToHex(frame.Data)}", false);
                OnFrameReceived?.Invoke(frame);
                HandleFrame(frame);
            }
        }

        // ==================== 处理请求 ====================
        private void HandleFrame(ModbusProtocol.ModbusFrame frame)
        {
            // 检查 UnitID（0xFF = 任意匹配；0 = 广播，当前不支持）
            if (frame.UnitId != _unitId && frame.UnitId != 0xFF)
            {
                Log($"UnitID 不匹配({frame.UnitId})，忽略", true);
                return;
            }

            switch (frame.FunctionCode)
            {
                case ModbusProtocol.FC_READ_HOLDING_REGS:
                    {
                        if (frame.Data.Length < 4)
                        {
                            SendRaw(ModbusProtocol.BuildException(frame.TransactionId, _unitId,
                                frame.FunctionCode, ModbusProtocol.EX_ILLEGAL_DATA));
                            return;
                        }

                        ushort start = (ushort)((frame.Data[0] << 8) | frame.Data[1]);
                        ushort count = (ushort)((frame.Data[2] << 8) | frame.Data[3]);

                        // 注意 start + count 要按 int 比较，否则 ushort 溢出会被绕过
                        if (count == 0 || count > 125 || start + count > _holdingRegs.Length)
                        {
                            SendRaw(ModbusProtocol.BuildException(frame.TransactionId, _unitId,
                                frame.FunctionCode, ModbusProtocol.EX_ILLEGAL_ADDR));
                            return;
                        }

                        var values = new ushort[count];
                        lock (_regLock)
                            for (int i = 0; i < count; i++)
                                values[i] = _holdingRegs[start + i];

                        SendRaw(ModbusProtocol.BuildReadResponse(frame.TransactionId, _unitId, values));
                        Log($"  → 返回寄存器[{start}..{start + count - 1}]: {string.Join(",", values)}", false);
                        break;
                    }

                case ModbusProtocol.FC_WRITE_SINGLE_REG:
                    {
                        if (!ModbusProtocol.TryGetWriteSingle(frame, out ushort addr, out ushort value))
                        {
                            SendRaw(ModbusProtocol.BuildException(frame.TransactionId, _unitId,
                                frame.FunctionCode, ModbusProtocol.EX_ILLEGAL_DATA));
                            return;
                        }

                        // 40002/40003/40005 是上位机的结果区，PLC 写这些地址一律拒绝
                        if (addr >= _holdingRegs.Length || IsWriteProtectedReg(addr))
                        {
                            Log($"  ✗ PLC 试图写只读寄存器 {addr}，拒绝", true);
                            SendRaw(ModbusProtocol.BuildException(frame.TransactionId, _unitId,
                                frame.FunctionCode, ModbusProtocol.EX_ILLEGAL_ADDR));
                            return;
                        }

                        // ★ 触发请求要【先判忙，再决定回什么帧】。
                        //   不能"先回显成功、再补一帧 0x06"：
                        //   Modbus 一个请求只对应一个响应，PLC 读到第一帧就收工，
                        //   补发的那帧 0x06 会被当成"上一帧的迟到响应"，导致 TID 错位。
                        if (addr == ModbusProtocol.REG_TRIGGER && value == 1 && !TryBeginTrigger())
                        {
                            ushort snBusy = GetRegister(ModbusProtocol.REG_SEQ);
                            // 本次触发没有被受理：寄存器保持 0（不写入 1），回异常帧
                            SetRegister(ModbusProtocol.REG_TRIGGER, 0);
                            Log($"  ⚠ 收到触发(SEQ={snBusy})，但上一次还在处理中 → 返回 0x06 从站忙", true);
                            SendRaw(ModbusProtocol.BuildException(frame.TransactionId, _unitId,
                                frame.FunctionCode, ModbusProtocol.EX_SLAVE_BUSY));
                            OnTriggerRejected?.Invoke(snBusy);
                            return;
                        }

                        SetRegister(addr, value);
                        Log($"  → 写寄存器 {addr} = {value}", false);

                        // 原样回显（Modbus 规定写单个寄存器的响应 = 请求原样返回）
                        SendRaw(ModbusProtocol.BuildWriteSingle(frame.TransactionId, _unitId, addr, value));

                        // ★ 触发逻辑
                        if (addr == ModbusProtocol.REG_TRIGGER && value == 1)
                        {
                            ushort sn = GetRegister(ModbusProtocol.REG_SEQ);

                            Log($"▶ 收到触发！SEQ={sn}", false);
                            // 状态立刻置"忙"，PLC 读到就知道要等
                            SetRegister(ModbusProtocol.REG_STATUS, ModbusProtocol.STATUS_BUSY);
                            SetRegister(ModbusProtocol.REG_DONE, 0);

                            // OnTrigger 在 Socket 线程上同步调用。
                            // 外部订阅者【必须】立刻返回（用 Task.Run 甩给别的线程），
                            // 否则这里会卡住收包线程，导致 PLC 的读请求没人回。
                            try { OnTrigger?.Invoke(sn); }
                            catch (Exception ex)
                            {
                                Log($"OnTrigger 处理异常: {ex.Message}", true);
                                SetResult(ModbusProtocol.STATUS_ERROR, 0);
                                EndTrigger();
                            }
                        }
                        break;
                    }

                case ModbusProtocol.FC_WRITE_MULTI_REGS:
                    {
                        if (!ModbusProtocol.TryGetWriteMulti(frame, out ushort start, out ushort[] values))
                        {
                            SendRaw(ModbusProtocol.BuildException(frame.TransactionId, _unitId,
                                frame.FunctionCode, ModbusProtocol.EX_ILLEGAL_DATA));
                            return;
                        }

                        if (start + values.Length > _holdingRegs.Length)
                        {
                            SendRaw(ModbusProtocol.BuildException(frame.TransactionId, _unitId,
                                frame.FunctionCode, ModbusProtocol.EX_ILLEGAL_ADDR));
                            return;
                        }

                        // 批量写时如果碰到只读区，整批拒绝（Modbus 没有部分成功的概念）
                        for (int i = 0; i < values.Length; i++)
                        {
                            if (IsWriteProtectedReg((ushort)(start + i)))
                            {
                                Log($"  ✗ PLC 试图批量写只读寄存器 {start + i}，整批拒绝", true);
                                SendRaw(ModbusProtocol.BuildException(frame.TransactionId, _unitId,
                                    frame.FunctionCode, ModbusProtocol.EX_ILLEGAL_ADDR));
                                return;
                            }
                        }

                        // 这次批量写里是否夹带了触发位（PLC 习惯把 SEQ 和触发位一起写）
                        bool hasTrigger = start <= ModbusProtocol.REG_TRIGGER
                                          && ModbusProtocol.REG_TRIGGER < start + values.Length
                                          && values[ModbusProtocol.REG_TRIGGER - start] == 1;

                        // 同 FC06：先判忙，再决定回什么帧
                        if (hasTrigger && !TryBeginTrigger())
                        {
                            ushort snBusy = GetRegister(ModbusProtocol.REG_SEQ);
                            Log($"  ⚠ 批量写触发(SEQ={snBusy})，但上一次还在处理中 → 返回 0x06 从站忙", true);
                            SendRaw(ModbusProtocol.BuildException(frame.TransactionId, _unitId,
                                frame.FunctionCode, ModbusProtocol.EX_SLAVE_BUSY));
                            SetRegister(ModbusProtocol.REG_TRIGGER, 0);
                            OnTriggerRejected?.Invoke(snBusy);
                            return;
                        }

                        lock (_regLock)
                            for (int i = 0; i < values.Length; i++)
                                _holdingRegs[start + i] = values[i];

                        Log($"  → 写多寄存器 {start}~{start + values.Length - 1}", false);
                        SendRaw(ModbusProtocol.BuildWriteMultiResponse(
                            frame.TransactionId, _unitId, start, (ushort)values.Length));

                        if (hasTrigger)
                        {
                            ushort sn = GetRegister(ModbusProtocol.REG_SEQ);

                            Log($"▶ 收到触发（批量写）！SEQ={sn}", false);
                            SetRegister(ModbusProtocol.REG_STATUS, ModbusProtocol.STATUS_BUSY);
                            SetRegister(ModbusProtocol.REG_DONE, 0);

                            try { OnTrigger?.Invoke(sn); }
                            catch (Exception ex)
                            {
                                Log($"OnTrigger 处理异常: {ex.Message}", true);
                                SetResult(ModbusProtocol.STATUS_ERROR, 0);
                                EndTrigger();
                            }
                        }
                        break;
                    }

                default:
                    Log($"不支持的功能码 0x{frame.FunctionCode:X2}", true);
                    SendRaw(ModbusProtocol.BuildException(frame.TransactionId, _unitId,
                        frame.FunctionCode, ModbusProtocol.EX_ILLEGAL_FUNC));
                    break;
            }
        }

        /// <summary>
        /// 是否是只读寄存器（上位机写，PLC 不许写）。
        /// 40001 触发、40004 序列号是给 PLC 写的；
        /// 40002 状态、40003 直径、40005 完成标志是上位机的结果区。
        /// </summary>
        private static bool IsWriteProtectedReg(ushort addr)
        {
            return addr == ModbusProtocol.REG_STATUS
                || addr == ModbusProtocol.REG_DIAM_X100
                || addr == ModbusProtocol.REG_DONE;
        }

        // ==================== 发送 ====================
        private void SendRaw(byte[] data)
        {
            if (_stream == null || _client?.Connected != true)
            {
                Log("发送失败（未连接）", true);
                return;
            }

            lock (_sendLock)
            {
                try
                {
                    _stream.Write(data, 0, data.Length);
                    _stream.Flush();
                    Log($"发送 {data.Length} 字节: {ModbusProtocol.ToHex(data, Math.Min(data.Length, 20))}{(data.Length > 20 ? " ..." : "")}", false);
                }
                catch (Exception ex)
                {
                    Log($"发送异常: {ex.Message}", true);
                    DisconnectClient();
                }
            }
        }

        private void DisconnectClient()
        {
            var addr = ClientAddress;
            try { _stream?.Dispose(); } catch { }
            try { _client?.Close(); } catch { }
            _stream = null;
            _client = null;
            ClientAddress = "";
            lock (_recvBuffer) _recvBuffer.Clear();
            if (!string.IsNullOrEmpty(addr))
            {
                Log($"客户端已断开: {addr}", false);
                OnClientChanged?.Invoke(false, addr);
            }
        }

        private void Log(string msg, bool isError) => OnLog?.Invoke(msg, isError);

        public void Dispose() => Stop();
    }
}