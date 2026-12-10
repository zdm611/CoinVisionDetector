using System;
using System.Collections.Generic;
using System.Text;

namespace Camerasample
{
    /// <summary>
    /// Modbus TCP 协议实现
    /// 
    /// 帧格式：
    /// ┌──────────────────── MBAP 头（7 字节）────────────────────┬─── PDU ───┐
    /// │ 事务ID(2) │ 协议ID(2,固定0) │ 长度(2) │ UnitID(1)        │ 功能码+数据 │
    /// └───────────┴────────────────┴─────────┴──────────────────┴───────────┘
    /// 
    /// 长度字段 = UnitID(1) + PDU 长度
    /// 
    /// 字节序：大端（网络字节序）  ← Modbus 规定大端
    /// </summary>
    public static class ModbusProtocol
    {
        public const int MBAP_SIZE = 7;

        // ===== 功能码 =====
        public const byte FC_READ_HOLDING_REGS = 0x03;   // 读保持寄存器
        public const byte FC_WRITE_SINGLE_REG  = 0x06;   // 写单个寄存器
        public const byte FC_WRITE_MULTI_REGS  = 0x10;   // 写多个寄存器

        // ===== 异常码 =====
        public const byte EX_NONE         = 0x00;
        public const byte EX_ILLEGAL_FUNC = 0x01;
        public const byte EX_ILLEGAL_ADDR = 0x02;
        public const byte EX_ILLEGAL_DATA = 0x03;
        public const byte EX_SLAVE_FAIL   = 0x04;
        public const byte EX_SLAVE_BUSY   = 0x06;   // 从站忙（正在处理上一次触发）

        // ===== 寄存器地址（对应 PLC 40001 起）=====
        public const ushort REG_TRIGGER     = 0x0000;   // 40001: 触发标志（PLC 写 1 触发）
        public const ushort REG_STATUS      = 0x0001;   // 40002: 结果状态
        public const ushort REG_DIAM_X100   = 0x0002;   // 40003: 直径 ×100（2512 = 25.12mm）
        public const ushort REG_SEQ         = 0x0003;   // 40004: 序列号（PLC 写）
        public const ushort REG_DONE        = 0x0004;   // 40005: 完成标志（上位机写 1）

        // ===== 状态码 =====
        public const ushort STATUS_BUSY       = 0;      // 忙（刚收到触发，还没出结果）
        public const ushort STATUS_OK         = 1;      // 合格
        public const ushort STATUS_NG         = 2;      // 不合格
        public const ushort STATUS_NO_OBJECT  = 3;      // 未找到硬币
        public const ushort STATUS_ERROR      = 4;      // 内部错误（相机掉线/异常）

        // ===== 直径换算 =====
        /// <summary>直径放大倍数：mm × 100 → 整数寄存器</summary>
        public const int DIAM_SCALE = 100;

        // ============================================================
        //  MBAP 帧结构
        // ============================================================
        public class ModbusFrame
        {
            public ushort TransactionId;   // 事务 ID
            public ushort ProtocolId;      // 协议 ID（固定 0）
            public ushort Length;          // 后续字节数（UnitID + PDU）
            public byte UnitId;            // 从站地址
            public byte FunctionCode;      // 功能码
            public byte[] Data = new byte[0];   // PDU 数据域（不含功能码）

            public override string ToString()
            {
                return $"TID={TransactionId} Unit={UnitId} FC=0x{FunctionCode:X2} Len={Length}";
            }
        }

        // ============================================================
        //  从缓冲区解析一帧
        // ============================================================
        /// <summary>
        /// 尝试从缓冲区头部解析一个完整的 Modbus TCP 帧
        /// </summary>
        /// <param name="buffer">接收缓冲区</param>
        /// <param name="frameLen">解析成功时返回完整帧长度</param>
        /// <param name="frame">解析出的帧</param>
        /// <returns>是否成功（缓冲区够一帧且格式正确）</returns>
        public static bool TryParseFrame(List<byte> buffer, out int frameLen, out ModbusFrame frame)
        {
            frameLen = 0;
            frame = null;

            // ① 至少要够 MBAP 头
            if (buffer.Count < MBAP_SIZE)
                return false;

            // ② 读长度字段（大端）
            ushort length = (ushort)((buffer[4] << 8) | buffer[5]);

            // ③ 检查长度合理性（UnitID + PDU 至少 2 字节）
            if (length < 2 || length > 260)
                return false;

            // ④ 完整帧长度 = 6（MBAP 前部分）+ Length  ← Length 包含 UnitID
            int totalLen = 6 + length;

            if (buffer.Count < totalLen)
                return false;

            // ⑤ 解析
            frame = new ModbusFrame
            {
                TransactionId = (ushort)((buffer[0] << 8) | buffer[1]),
                ProtocolId    = (ushort)((buffer[2] << 8) | buffer[3]),
                Length        = length,
                UnitId        = buffer[6],
            };

            // ⑥ 检查协议 ID（必须为 0）
            if (frame.ProtocolId != 0)
                return false;

            // ⑦ 功能码在位置 7
            frame.FunctionCode = buffer[7];

            // ⑧ 数据域：从 8 开始，到 totalLen
            int dataLen = totalLen - 8;
            if (dataLen > 0)
            {
                frame.Data = new byte[dataLen];
                buffer.CopyTo(8, frame.Data, 0, dataLen);
            }

            frameLen = totalLen;
            return true;
        }

        // ============================================================
        //  构造：读保持寄存器请求 FC=0x03
        // ============================================================
        public static byte[] BuildReadHolding(ushort tid, byte unitId, ushort startAddr, ushort count)
        {
            // PDU: FC(1) + 起始地址(2) + 数量(2) = 5 字节
            // 长度 = UnitID(1) + PDU(5) = 6
            byte[] buf = new byte[12];
            WriteMBAP(buf, tid, 6, unitId);
            buf[7] = FC_READ_HOLDING_REGS;
            WriteU16BE(buf, 8, startAddr);
            WriteU16BE(buf, 10, count);
            return buf;
        }

        // ============================================================
        //  构造：写单个寄存器 FC=0x06
        // ============================================================
        public static byte[] BuildWriteSingle(ushort tid, byte unitId, ushort addr, ushort value)
        {
            // PDU: FC(1) + 地址(2) + 值(2) = 5 字节
            // 长度 = 1 + 5 = 6
            byte[] buf = new byte[12];
            WriteMBAP(buf, tid, 6, unitId);
            buf[7] = FC_WRITE_SINGLE_REG;
            WriteU16BE(buf, 8, addr);
            WriteU16BE(buf, 10, value);
            return buf;
        }

        // ============================================================
        //  构造：写多个寄存器 FC=0x10
        // ============================================================
        public static byte[] BuildWriteMulti(ushort tid, byte unitId, ushort startAddr, ushort[] values)
        {
            int byteCount = values.Length * 2;
            // PDU: FC(1) + 起始(2) + 数量(2) + 字节数(1) + 数据(N)
            int pduLen = 6 + byteCount;
            // 长度 = UnitID(1) + PDU
            int lengthField = 1 + pduLen;

            byte[] buf = new byte[6 + lengthField];   // 6 = MBAP 前6字节(不含UnitID)
            WriteMBAP(buf, tid, (ushort)lengthField, unitId);
            buf[7] = FC_WRITE_MULTI_REGS;
            WriteU16BE(buf, 8, startAddr);
            WriteU16BE(buf, 10, (ushort)values.Length);
            buf[12] = (byte)byteCount;

            int offset = 13;
            foreach (var v in values)
            {
                WriteU16BE(buf, offset, v);
                offset += 2;
            }
            return buf;
        }

        // ============================================================
        //  构造：响应（读保持寄存器）
        // ============================================================
        public static byte[] BuildReadResponse(ushort tid, byte unitId, ushort[] values)
        {
            int byteCount = values.Length * 2;
            int pduLen = 2 + byteCount;     // FC(1) + 字节数(1) + 数据
            int lengthField = 1 + pduLen;   // MBAP 长度字段值 = UnitID(1) + PDU

            byte[] buf = new byte[6 + lengthField];
            WriteMBAP(buf, tid, (ushort)lengthField, unitId);
            buf[7] = FC_READ_HOLDING_REGS;
            buf[8] = (byte)byteCount;

            int offset = 9;
            foreach (var v in values)
            {
                WriteU16BE(buf, offset, v);
                offset += 2;
            }
            return buf;
        }

        // ============================================================
        //  构造：写多寄存器响应（FC + 起始地址 + 数量）
        // ============================================================
        public static byte[] BuildWriteMultiResponse(ushort tid, byte unitId, ushort start, ushort count)
        {
            byte[] buf = new byte[12];
            WriteMBAP(buf, tid, 6, unitId);
            buf[7] = FC_WRITE_MULTI_REGS;
            WriteU16BE(buf, 8, start);
            WriteU16BE(buf, 10, count);
            return buf;
        }

        // ============================================================
        //  构造：异常响应
        //  功能码 | 0x80，后跟异常码
        // ============================================================
        public static byte[] BuildException(ushort tid, byte unitId, byte fc, byte exCode)
        {
            byte[] buf = new byte[9];
            WriteMBAP(buf, tid, 3, unitId);    // 长度 = 1 + 2
            buf[7] = (byte)(fc | 0x80);        // 置最高位 = 异常标志
            buf[8] = exCode;                   // 异常码
            return buf;
        }

        // ============================================================
        //  从帧里提取写单寄存器的地址和值
        // ============================================================
        public static bool TryGetWriteSingle(ModbusFrame frame, out ushort addr, out ushort value)
        {
            addr = 0; value = 0;

            if (frame.FunctionCode != FC_WRITE_SINGLE_REG) return false;
            if (frame.Data.Length < 4) return false;

            addr  = (ushort)((frame.Data[0] << 8) | frame.Data[1]);
            value = (ushort)((frame.Data[2] << 8) | frame.Data[3]);
            return true;
        }

        // ============================================================
        //  从帧里提取写多寄存器的地址和值数组
        // ============================================================
        public static bool TryGetWriteMulti(ModbusFrame frame, out ushort startAddr, out ushort[] values)
        {
            startAddr = 0;
            values = null;

            if (frame.FunctionCode != FC_WRITE_MULTI_REGS) return false;
            if (frame.Data.Length < 5) return false;

            startAddr = (ushort)((frame.Data[0] << 8) | frame.Data[1]);
            int count = (frame.Data[2] << 8) | frame.Data[3];
            int byteCount = frame.Data[4];

            if (frame.Data.Length < 5 + byteCount) return false;

            values = new ushort[count];
            for (int i = 0; i < count; i++)
            {
                int off = 5 + i * 2;
                values[i] = (ushort)((frame.Data[off] << 8) | frame.Data[off + 1]);
            }
            return true;
        }

        // ============================================================
        //  直径换算：mm ↔ 整数寄存器（×100）
        // ============================================================
        /// <summary>mm → 寄存器值。25.12 → 2512。负数/超范围钳位到 0。</summary>
        public static ushort DiamMmToReg(double diamMm)
        {
            if (double.IsNaN(diamMm) || diamMm <= 0) return 0;
            double v = diamMm * DIAM_SCALE;
            if (v >= ushort.MaxValue) return ushort.MaxValue;   // 655.35 mm 上限
            return (ushort)Math.Round(v, MidpointRounding.AwayFromZero);
        }

        /// <summary>寄存器值 → mm。2512 → 25.12。</summary>
        public static double RegToDiamMm(ushort reg)
        {
            return reg / (double)DIAM_SCALE;
        }

        // ============================================================
        //  异常码转文字（接收方用来解释异常）
        // ============================================================
        public static string ExceptionCodeToString(byte exCode)
        {
            switch (exCode)
            {
                case 0x01: return "非法功能码（该功能码不支持）";
                case 0x02: return "非法数据地址（地址越界）";
                case 0x03: return "非法数据值（数量/参数越界）";
                case 0x04: return "从站设备故障";
                case 0x05: return "已接受（需较长时间处理）";
                case 0x06: return "从站设备忙";
                case 0x0A: return "网关路径不可用";
                case 0x0B: return "网关目标无响应";
                default:   return $"未知异常(0x{exCode:X2})";
            }
        }

        // ============================================================
        //  状态码 → 文字
        // ============================================================
        public static string StatusToString(ushort status)
        {
            switch (status)
            {
                case STATUS_BUSY:      return "忙";
                case STATUS_OK:        return "合格";
                case STATUS_NG:        return "不合格";
                case STATUS_NO_OBJECT: return "未找到";
                case STATUS_ERROR:     return "错误";
                default:               return $"未知({status})";
            }
        }

        // ============================================================
        //  判断是否是异常功能码（最高位为 1）
        // ============================================================
        public static bool IsExceptionFunctionCode(byte fc)
        {
            return (fc & 0x80) != 0;
        }

        // ============================================================
        //  十六进制显示
        // ============================================================
        public static string ToHex(byte[] data, int limit = -1)
        {
            if (data == null || data.Length == 0) return "";
            int n = limit < 0 ? data.Length : Math.Min(limit, data.Length);
            var sb = new StringBuilder();
            for (int i = 0; i < n; i++)
            {
                sb.Append(data[i].ToString("X2"));
                sb.Append(' ');
            }
            return sb.ToString().TrimEnd();
        }

        // ============================================================
        //  内部：写 MBAP 头（大端）
        // ============================================================
        private static void WriteMBAP(byte[] buf, ushort tid, ushort length, byte unitId)
        {
            WriteU16BE(buf, 0, tid);       // 事务 ID
            WriteU16BE(buf, 2, 0);         // 协议 ID = 0
            WriteU16BE(buf, 4, length);    // 长度
            buf[6] = unitId;               // Unit ID
        }

        private static void WriteU16BE(byte[] buf, int offset, ushort value)
        {
            buf[offset]     = (byte)(value >> 8);
            buf[offset + 1] = (byte)(value & 0xFF);
        }
    }
}