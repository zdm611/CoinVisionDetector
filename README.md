# Camerasample — 硬币尺寸检测上位机

工业相机 + 背光 + Halcon 亚像素测量的上位机程序。
由 PLC 通过 Modbus TCP 软触发相机拍照，检测硬币直径，结果回写 PLC 并存入 SQL Server。

---

## 一、目录结构

```
Camerasample\
├── Camerasample.sln              Visual Studio 解决方案
├── Camerasample.csproj           项目文件（.NET Framework 4.8 / x64 / C# 8.0）
│
├── App.xaml / App.xaml.cs        程序入口
├── MainWindow.xaml               ★ 界面布局
├── MainWindow.xaml.cs            ★ 主逻辑（触发流程、渲染、配方、数据库调用）
│
├── AppConfig.cs                  ★ 配置：AppConfig.json 的读写与合法性校验
├── FileLogger.cs                 ★ 日志：按天切分到 Logs\，每条立即刷盘
├── ImageArchiver.cs              ★ 图像存档：NG 图存到 Images\日期\NG\
├── CameraManager.cs              ★ 相机管理：连接/取流/掉线自动重连
├── RecipeManager.cs              ★ 配方管理：多套工件参数的切换与增删
├── DatabaseWriter.cs             ★ SQL Server 记录：自动建库建表 + 逐件记录
│
├── HalconCoinDetector.cs         ★ 检测算法：亚像素边缘 + 径向射线拟合圆
├── ModbusProtocol.cs             Modbus TCP 帧编解码
├── ModbusTcpServer.cs            Modbus 从站（上位机当 Server，PLC 当 Client）
│
├── packages.config               NuGet 包清单
├── packages\                     依赖库（Newtonsoft.Json 13.0.3）
├── Properties\                   程序集信息、资源
└── App.config
```

**运行时自动生成**（不用 git 管理，删了会重建）：

```
bin\Debug\
├── AppConfig.json               配置文件（首次运行自动生成）
├── Recipes\                     配方文件（首次运行生成「默认」，之后每套一个 .json）
├── Logs\yyyy-MM-dd.log          运行日志
└── Images\yyyy-MM-dd\{OK|NG}\   存档图像
```

---

## 二、程序流程

```
【PLC 侧】
  写 40001 = 1  ──────────────────────────────┐
  写 40004 = 工件序列号                        │
                                              ▼
【上位机】ModbusTcpServer
  收包 → 判忙 → 状态置"忙(0)" → 触发 OnTrigger
                                              │
                                              ▼
【MainWindow.ModbusTrigger】（在 Socket 线程上，必须立刻返回）
  ├ 相机不可用 → 直接回 STATUS_ERROR
  └ 发软触发命令（丢线程池执行，不阻塞收包线程）
                                              │
                                              ▼
【CameraManager】SetCommandValue("TriggerSoftware")
                                              │
                                              ▼
【相机 SDK 回调】OnFrameGrabed
  深拷贝像素 → 清失败计数 → 抛 OnFrame
                                              │
                                              ▼
【MainWindow.CameraOnFrame】（SDK 取流线程，只能做轻量操作）
  ├ 更新预览缓冲
  └ 触发帧打标记塞进处理队列
                                              │
                                              ▼
【处理线程】BlockingCollection 消费
  ├ HalconCoinDetector.Detect → 圆心/半径/直径
  ├ 判定（当前配方的标称 ± 公差）
  ├ NG → 存档图像
  └ CompleteTrigger
        ├ 写 40002 状态 / 40003 直径×100 / 40005 完成=1
        ├ 40001 复位为 0
        ├ 解除忙锁
        ├ 写 SQL Server
        └ 更新统计
                                              │
【PLC 侧】                                     ▼
  读 40002~40005 ← 拿到结果（40005=1 表示就绪）
```

---

## 三、Modbus 寄存器映射

保持寄存器，**PLC 编号 = 报文地址 + 40001**

| 报文地址 | PLC 编号 | 名称 | 谁写 | 说明 |
|---|---|---|---|---|
| 0x0000 | 40001 | 触发 | **PLC** | 写 1 触发。程序处理完自动清 0 |
| 0x0001 | 40002 | 状态 | 上位机 | 0=忙 1=OK 2=NG 3=未找到 4=错误 |
| 0x0002 | 40003 | 直径×100 | 上位机 | 2516 = 25.16 mm |
| 0x0003 | 40004 | 序列号 | **PLC** | 工件号，原样回写进数据库 |
| 0x0004 | 40005 | 完成标志 | 上位机 | 写 1 表示结果就绪 |

**支持的功能码：** 0x03 读保持寄存器 / 0x06 写单个 / 0x10 写多个

**忙保护：** 上一次触发还没出结果又来触发，返回异常码 **0x06（从站忙）**，PLC 能明确知道这次没被受理。

**只读保护：** PLC 写 40002/40003/40005 会回异常码 **0x02（非法地址）**，防止误改结果区。

---

## 四、检测算法

**一轮检测三步：**

```
① 粗定位（找硬币在哪、大概多大）
   边缘检测 edges_sub_pix → 长轮廓筛选 → 拟合圆
   为什么不用二值化：低曝光时硬币和周围背景灰度太接近会连成一片，
   导致找不到。边缘法只要有一点对比度就能工作。

② 亚像素精定位（求准确半径）
   从粗定位圆心向 360 个方向发径向射线
   每条射线找灰度梯度最大处（抛物线插值到亚像素）
   → 得到 360 个真实的物理边缘点

③ 拟合圆
   fit_circle_contour_xld(geometric) → 圆心、半径
   直径 = 半径 × 2 × MmPerPixel
```

**为什么这样比二值化准：**

```
二值化：阈值 127 切在边缘渐变带的某个位置，曝光一变就跟着漂
        → 实测重复性只有 50μm

梯度峰：找"最陡的地方"，它是物理边缘，不受曝光影响
        → 实测重复性 6~8μm（接近寄存器量化极限）
```

**实测性能：**

| 指标 | 数值 |
|---|---|
| 重复性（同位置 20 次） | 极差 6~8 μm |
| 曝光敏感度（1500~5000μs） | 档间极差 3.1 μm |
| 单次检测耗时 | 17~25 ms |
| 单件端到端节拍 | 100~180 ms |

---

## 五、配置文件（AppConfig.json）

首次运行自动生成在 `bin\Debug\`。

### 标定与判定
| 参数 | 默认 | 说明 |
|---|---|---|
| `MmPerPixel` | 0.039717 | 像素→毫米。**相机挪动后必须重新标定** |
| `NominalMm` | 25.0 | 标称尺寸 |
| `ToleranceMm` | 0.1 | 公差（正负对称） |

> 注：这三个参数实际由**当前配方**决定，AppConfig 里的是"配方目录为空时"的兜底值。

### Modbus
| 参数 | 默认 | 说明 |
|---|---|---|
| `ModbusPort` | 502 | 标准端口需管理员权限；普通用户可用 9900 等 |
| `UnitId` | 1 | 从站地址 |

### 相机
| 参数 | 默认 | 说明 |
|---|---|---|
| `ExposureUs` | 4000 | 曝光（微秒）。目标：亮区灰度 230~245，**不能到 255 饱和** |
| `Gain` | 0 | 增益 |
| `ImageNodeNum` | 5 | 取流缓冲深度 |

### 触发
| 参数 | 默认 | 说明 |
|---|---|---|
| `TriggerTimeoutMs` | 2000 | 触发后多久没出图判失败。建议取曝光时间的 3~5 倍 |

### 掉线重连（被动策略）
| 参数 | 默认 | 说明 |
|---|---|---|
| `ReconnectFailThreshold` | 3 | 连续几次"触发后没出帧"才判掉线 |
| `ReconnectDelayMs` | 500 | 指数退避起点 |
| `ReconnectMaxDelayMs` | 10000 | 退避封顶 |

### 存档
| 参数 | 默认 | 说明 |
|---|---|---|
| `SaveNgImages` | true | 存 NG 图（排查问题最重要） |
| `SaveAllImages` | false | 存全部图（调试用，很占磁盘） |
| `ImageKeepDays` | 7 | 图像保留天数，0=永不清理 |
| `LogKeepDays` | 30 | 日志保留天数 |

### 数据库
| 参数 | 默认 | 说明 |
|---|---|---|
| `EnableDatabase` | true | 关掉也能正常测量，只是不留档 |
| `DbServer` | "." | SQL Server 地址 |
| `DbName` | "CoinVision" | 库名，不存在会自动创建 |

---

## 六、参数配方（Recipes\）

**为什么要配方：** 同一条产线测不同工件（1元/5角/磨损件），标称、公差、曝光都可能不同。
换型时改配置文件再重启会停线，所以做成运行时切换。

**文件格式** `Recipes\1元硬币.json`：

```json
{
  "Name": "1元硬币",
  "MmPerPixel": 0.039717,
  "NominalMm": 25.00,
  "ToleranceMm": 0.10,
  "ExposureUs": 4000.0
}
```

**界面操作：**

| 按钮 | 行为 |
|---|---|
| 下拉框 | 切换配方 → 参数立即生效，**曝光直接下发相机（不用重开）** |
| 保存 | 把右侧输入框的值写进当前配方文件并生效 |
| 新建 | 以当前配方为模板创建一份新的 |
| 删除 | 删前确认；若删的是当前配方，自动切到剩下的第一个；**最后一份不允许删** |

---

## 七、数据库（SQL Server）

**首次运行自动建库建表**，无需手工执行脚本。连接用 Windows 身份验证。

### 表 1：`MeasureRecord`（每件一条）

| 字段 | 类型 | 说明 |
|---|---|---|
| `Id` | BIGINT | 自增主键 |
| `MeasureTime` | DATETIME2(3) | 测量时间 |
| `SequenceNo` | INT | PLC 序列号（40004） |
| `Status` | TINYINT | 0/1/2/3/4 |
| `DiamMm` | DECIMAL(10,3) | 实测直径 |
| `DiamReg` | INT | 写回 PLC 的寄存器值（×100） |
| `NominalMm` | DECIMAL(10,3) | **当时的标称值** |
| `ToleranceMm` | DECIMAL(10,3) | **当时的公差** |
| `DeviationMm` | DECIMAL(10,3) | 偏差 = 实测 − 标称 |
| `RecipeName` | NVARCHAR(64) | 当时用的配方 |
| `MmPerPixel` | DECIMAL(12,8) | 当时的标定值 |
| `ElapsedMs` | INT | 端到端耗时 |
| `IsNgImage` | BIT | 是否有 NG 图存档 |

**为什么存"当时的"标称和公差**：事后翻记录时能还原"这件是按什么标准判的"，
否则改了配方之后看旧数据会误以为判错了。

### 表 2：`RecipeChange`（配方切换追溯）

| 字段 | 说明 |
|---|---|
| `ChangeTime` | 切换时间 |
| `FromRecipe` / `ToRecipe` | 从哪套到哪套 |
| `Operator` | Windows 用户名 |
| `Note` | 备注（界面切换 / 删除时自动切换） |

### 常用查询

```sql
-- 最近 50 件
SELECT TOP 50 MeasureTime, SequenceNo, Status, DiamMm, DeviationMm, RecipeName
FROM dbo.MeasureRecord ORDER BY Id DESC;

-- 某一天的良率
SELECT RecipeName,
       COUNT(*) AS 总数,
       SUM(CASE WHEN Status=1 THEN 1 ELSE 0 END) AS OK数,
       CAST(SUM(CASE WHEN Status=1 THEN 1 ELSE 0 END)*100.0/COUNT(*) AS DECIMAL(5,2)) AS 良率
FROM dbo.MeasureRecord
WHERE MeasureTime >= '2026-12-10' AND MeasureTime < '2026-12-11'
GROUP BY RecipeName;

-- 某批次追溯（按序列号）
SELECT * FROM dbo.MeasureRecord WHERE SequenceNo = 101;

-- 尺寸分布（每 10μm 一档）
SELECT DiamReg, COUNT(*) AS 件数
FROM dbo.MeasureRecord WHERE Status IN (1,2)
GROUP BY DiamReg ORDER BY DiamReg;
```

---

## 八、相机掉线自动重连

**策略：被动检测**
不是定时 ping 相机，而是"发了触发但帧没来"才计失败。

> **为什么不能用"软触发命令失败"判断掉线：**
> 实测拔掉网线后 `SetCommandValue("TriggerSoftware")` 仍然成功返回
> （SDK 只是把命令写进 GenICam 寄存器，网络断了它并不知道）。

**状态机：**

```
Disconnected ──Connect()──> Connected
     ↑                          │
     │                  连续 N 次"触发后没出帧"
     │                          ▼
     └───重连失败──── Reconnecting ──成功──> Connected
```

**重连延迟（指数退避）：** 500 → 1000 → 2000 → 4000 → 8000 → 10000(封顶)，无限重试

**重连期间 PLC 触发：** 立刻回 `STATUS_ERROR`，不会让 PLC 干等。

**实测记录（拔网线）：**

```
连续失败 1/3 → 2/3 → 3/3 → 启动重连
第1~5 次重连失败（相机未通电）
第6 次重连成功
恢复后触发正常，读数与掉线前一致
```

---

## 九、文件产物

| 内容 | 位置 | 命名 |
|---|---|---|
| 日志 | `Logs\2026-12-10.log` | 按天切分，每条立即刷盘 |
| NG 图 | `Images\2026-12-10\NG\` | `000123_20261210_203512_NG_2516_seq101.bmp` |
| OK 图 | `Images\2026-12-10\OK\` | 只有开 `SaveAllImages` 才有 |
| 配方 | `Recipes\1元硬币.json` | 文件名即配方名 |
| 配置 | `AppConfig.json` | 首次运行生成 |

**图像序号**程序重启会扫描已有文件接着编号，不会重复。

---

## 十、踩过的坑

| 问题 | 原因 | 解决 |
|---|---|---|
| `0x80000203` 打开失败 | 程序被强杀后相机连接锁未释放 | 程序已内置自动重试 2 次（500/1000ms） |
| 断网后不重连 | 软触发命令断网时照样返回成功 | 改用"帧没来"作判据 |
| 超时变成 4 秒 | `SetCommandValue` 断网时阻塞 2 秒 | 丢线程池异步执行 |
| 第二次触发就卡死 | 处理线程跨线程改 WPF 控件抛异常后退出 | 统计更新全部包 Dispatcher |
| 曝光一变测量值就漂 | 二值化阈值切在边缘渐变带上 | 改用灰度梯度峰 + 径向射线 |
| 低曝光检测失败 | 硬币和背景灰度都小于 127 连成一片 | 粗定位改用边缘检测 |
| 重连只试 1 次就停 | `Connect()` 失败把状态设成 Disconnected，跳出 while | `SetFailState` 重连中保持 Reconnecting |
| NG 图序号重复 | 程序重启计数器归零 | 启动时扫描历史文件续接 |

---

## 十一、编译与运行

### 前置依赖（必须自己装）

本项目**不包含**以下商业软件的 DLL，需要自行安装并调整 csproj 里的 `HintPath`：

| 依赖 | 说明 | 需修改的路径 |
|---|---|---|
| **HALCON 26.05** | 机器视觉算法库 | `halcondotnet.dll` 的 HintPath |
| **海康 MVS SDK** | 相机控制库 | `MvCameraControl.Net.dll` 的 HintPath |
| **SQL Server 2022** | 可选，不装也能跑（`EnableDatabase=false`） | — |

打开 `Camerasample.csproj`，把这两处改成本机实际路径：

```xml
<Reference Include="MvCameraControl.Net">
  <HintPath>你的MVS安装路径\MvCameraControl.Net.dll</HintPath>
</Reference>
<Reference Include="halcondotnet">
  <HintPath>C:\Program Files\MVTec\HALCON-26.05-Progress\bin\dotnet35\halcondotnet.dll</HintPath>
</Reference>
```

> HALCON 的 `halcon.dll`（约 70MB）由 csproj 里 `CopyHalconDlls` 生成后事件自动拷贝到输出目录，
> 不需要手工复制，也不会进版本库。

### 编译

```
用 Visual Studio 打开 Camerasample.sln → 全部重新生成
```

或命令行：

```
MSBuild Camerasample.csproj /t:Rebuild /p:Configuration=Debug /p:Platform=x64
```

**平台必须选 x64**：`MvCameraControl.Net.dll` 是 AMD64 的，AnyCPU 会报 `BadImageFormatException`。

### 运行前确认

1. **MVS 已关闭**（相机独占，否则报 `0x80000203`）
2. SQL Server 服务已启动（不用数据库可设 `EnableDatabase=false`）
3. 端口 502 需要管理员权限，否则改 `ModbusPort`（如 9900）

### 运行

```
① 双击 bin\Debug\Camerasample.exe
② 点「打开相机」→ 等状态显示"相机已连接"
③ 点「启动从站」→ 显示监听端口
④ PLC 写 40001=1 触发
```

---

## 十二、设计决策记录

这里记录几个"为什么这样做"的选择，都是实测踩出来的。

### 1. 为什么不用二值化阈值测直径

```
二值化：阈值 127 切在边缘渐变带的某个位置
       曝光一变，渐变带平移，切点跟着动 → 半径漂移
       实测重复性只有 50 μm

梯度峰：找灰度变化最陡的位置，那是物理边缘
       它不依赖绝对灰度，曝光变化只影响曲线幅度不影响峰值位置
       实测重复性 6~8 μm
```

### 2. 为什么粗定位不用二值化

低曝光时硬币（灰度 17）和周围背景（灰度 59）都小于 127，
二值化后连成一片，找不到硬币。改成边缘检测只要有一点对比度就能工作。

### 3. 为什么不能用"软触发命令失败"判断相机掉线

**实测拔掉网线后，`SetCommandValue("TriggerSoftware")` 仍然成功返回。**
因为 SDK 只是把命令写进 GenICam 寄存器，网络断了它并不知道。

唯一可靠的判据是：**发了触发，但帧没来。**

### 4. 为什么把软触发丢到线程池

断网时 `SetCommandValue` 会阻塞 2 秒以上，
如果在 Modbus 收包线程上同步调用，会把 PLC 的读请求全部堵住。

### 5. 为什么统计更新必须包 Dispatcher

处理线程直接改 WPF 控件会抛"调用线程无法访问此对象"，
**那个异常会让整个处理线程退出**。表现为"第二次触发超时、第三次忙碌拒绝"，
看起来像相机故障，实际是 UI 线程问题。这个 bug 排查了很久。

### 6. 为什么数据库要存"当时的"标称值和公差

事后翻记录时要能还原"这件是按什么标准判的"。
否则改了配方之后看旧数据，会误以为当时判错了。

### 7. 为什么重连延迟要指数退避

相机没通电时，快速重试只会把日志刷满、CPU 打满。
500 → 1000 → 2000 → 4000 → 8000 → 10000（封顶）。

---

## 十三、仍需注意

**① 绝对准确度未最终确认**

当前读数约 25.16 mm，标称 25.00 mm。差 0.16 mm 的来源可能是：
- 这枚硬币实际就偏大（1元硬币铸造公差 ±0.1mm 是正常的）
- 或标定值仍有偏差

需要有标准量块或用卡尺实测硬币才能定论。

**② 标定值 0.039717 的来源**

用精度 ±5μm 的棋盘格标定板（格距 6mm）实测：
拍摄时硬币压在标定板上（同一平面），中心 ROI 投影法求格子周期
→ 两帧实测 151.224 / 151.500 px → 0.039676 / 0.039757 → 取 0.039717。

**相机镜头位置变动后必须重新标定。**

**③ 被动重连的固有局限**

没有触发时，即使相机掉线也不会被发现。如果产线有长时间空闲期，需要加心跳检测。

**④ 畸变未校正**

画面不同位置放大倍率略有差异（实测换位置约差 30~80 μm）。
如果工件位置不固定且要求 ±25 μm 精度，需要做畸变校正。

**⑤ 配方切换时曝光变化已自动下发**

`ExposureTime` 是 GenICam 的运行时参数，改完下一帧生效，不需要重开相机。
只有 `TriggerMode`、`PixelFormat` 这类结构性参数才需要重新配置。