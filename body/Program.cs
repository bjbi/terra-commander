using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace TerrariaBot
{
    // ═══════════════ 二进制读写（Terraria 网络协议格式） ═══════════════
    // 包结构: [2字节 Int16 总长度(含类型+负载)] [1字节 类型] [负载]
    // String: 7-bit 长度前缀 + UTF-8
    static class Proto
    {
        public static void Write7Bit(BinaryWriter bw, int value)
        {
            uint v = (uint)value;
            while (v >= 0x80) { bw.Write((byte)(v | 0x80)); v >>= 7; }
            bw.Write((byte)v);
        }

        public static void WriteString(BinaryWriter bw, string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s ?? "");
            Write7Bit(bw, b.Length);
            bw.Write(b);
        }

        public static string ReadString(BinaryReader br)
        {
            int len = Read7Bit(br);
            if (len < 0 || len > 4096) return "";
            byte[] b = br.ReadBytes(len);
            return Encoding.UTF8.GetString(b);
        }

        public static int Read7Bit(BinaryReader br)
        {
            int result = 0, shift = 0;
            byte b;
            do
            {
                b = br.ReadByte();
                result |= (b & 0x7F) << shift;
                shift += 7;
            } while ((b & 0x80) != 0 && shift < 35);
            return result;
        }

        // 发送一个完整包（len 字段 = 整个包字节数，含 len 字段自身 2 字节 + type 1 字节）
        // ★ lock(bw)：主循环每 tick 发 PlayerUpdate 与 stdin 命令线程 ReceiveCommand→SendChat 会并发写
        //   同一 _bw（NetworkStream）。BinaryWriter 非线程安全，分多次 Write 不串行化会导致
        //   包字节交错 → 服务器解析错乱掉线。锁对象即 bw 本身（每 Bot 一个实例，串行化完整写序列）。
        public static void SendPacket(BinaryWriter bw, byte type, byte[] payload)
        {
            lock (bw)
            {
                short len = (short)(3 + payload.Length); // 2(len) + 1(type) + payload
                bw.Write(len);
                bw.Write(type);
                bw.Write(payload);
                bw.Flush();
            }
        }

        // 发送仅类型无负载的包
        public static void SendRaw(BinaryWriter bw, byte type)
        {
            lock (bw)
            {
                bw.Write((short)3); // len = 3 (2+1)
                bw.Write(type);
                bw.Flush();
            }
        }

        // 读取一个完整包: 返回 (type, payload)
        public static (byte type, byte[] payload) ReadPacket(BinaryReader br)
        {
            short len = br.ReadInt16();
            byte type = br.ReadByte();
            int payloadLen = len - 3;
            byte[] payload = payloadLen > 0 ? br.ReadBytes(payloadLen) : Array.Empty<byte>();
            return (type, payload);
        }
    }

    class Bot
    {
        static readonly Random MainRand = new();
        TcpClient _tcp;
        NetworkStream _ns;
        BinaryWriter _bw;
        BinaryReader _br;
        string _name;
        int _chatInterval;   // 聊天间隔 (tick 数, 每 tick=50ms)，0=不聊天
        string[] _chatMsgs;
        bool _walk;          // 是否走动
        bool _attack;        // 自动锁敌攻击
        int _weaponId;       // 武器物品 ID（放背包槽0，selectedItem=0 使用）
        int _helmetId;       // 头盔 ID（装备槽50）
        int _chestId;        // 胸甲 ID（装备槽51）
        int _legsId;         // 腿甲 ID（装备槽52）
        int[] _inventory;    // 背包物品数组（槽0-49，0=空），0 号位放主武器
        int[] _invStack;     // 背包堆叠数（拾取合并用），与 _inventory 一一对应
        int _potionSlot = -1;// 药水所在背包槽（自动喝药用）
        Dictionary<int, (float X, float Y, int Life, short Type, int Ticks)> _npcs = new();  // NPC 追踪: id -> 位置+血量+类型+最后更新时间
        int _attackStall = 0;         // 追击停滞计数（撞墙顶住连续不动超阈值 → 放弃目标重扫，防卡死）
        int _attackBlockId = -1;      // 卡死放弃过的目标 id（冷却期内不再锁它，防原地反复追同一目标）
        int _attackBlockTick = 0;     // 卡死目标冷却倒数
        int _retreatTick = 0;         // 撞墙放弃后反向走开计数（脱离卡点，防"放弃→冷却→又锁同一只→又撞墙"死循环）
        int _attackRange = 80;        // ★ 打怪索敌范围（格，可调：命令"索敌 <N>"或悬浮窗，clamp 20-300）
        int _attackTargetId = -1;     // 当前追击的目标 id（追太久放弃检测用）
        int _attackChaseTick = 0;     // 追击同一目标累计 tick（>200 即 10 秒 → 放弃，防追怪满图跑）
        bool _attackWasOn = false;    // 攻击模式边沿检测（进入攻击瞬间记录起始点）
        float _attackHomeX = 0, _attackHomeY = 0;   // 攻击模式起始位置（跑出 150 格 → 放弃追击回撤，防乱跑）
        int _attackGiveUpTick = 0;    // 全局放弃冷却（追怪失败后 5 秒不索敌——不依赖怪 id，防 _npcs 重建后冷却失效重追）
        bool _attackReturning = false; // 回防区状态：放弃追怪后走回起始点才恢复索敌（防在远处原地索敌→又追远怪→循环）
        int _sectionReqTick = 0;      // 未知区块请求节流（挖未知格时请求真实地图，防左移穿墙卡死）
        int _blastLogTick = 0;        // KillTile 发送诊断日志节流
        bool _followBreak = true;     // ★ 跟随破坏模式（用户要求 2026-08-15）：默认开=挖穿阻挡方块；关=纯走不破坏（卡墙站定等）
        // 地上物品追踪: id -> (位置/速度/堆叠/前缀/类型) —— 拾取要主动发 type 21 包（服务器不自动捡）
        Dictionary<int, (float X, float Y, float VX, float VY, short Stack, byte Prefix, byte NoDelay, short Type)> _items = new();
        // ★ 拾取防抽搐：同物品多次拾取失败（服务器拒绝：reservedFor 他人/背包满/格式校验）→ 黑名单忽略，
        //   否则服务器每帧广播该物品 → bot 每帧重试 = 疯狂发包抽搐 + 占满主循环不能散步（实测 5 bot 抢同一火把）
        Dictionary<int, int> _pickupTries = new();   // itemId -> 已尝试发送次数（成功拾取则不会累计）
        HashSet<int> _pickupIgnore = new();          // itemId -> 失败≥3 次，忽略（不再追踪/尝试）
        int _pickupItemId = -1, _pickupStartTick = 0; // 当前追捡物品 + 起始 tick（超时 10s 放弃：防物理走不到 → pickup 卡死）
        int _pickupCooldown = 0;                     // 拾取失败全局冷却 tick（5 秒：期间不捡专心散步，防 35 个堆积掉落物逐个尝试 = 长期卡拾取）
        int _life = 100, _maxLife = 100;  // 血量（自动喝药判断）
        int _healTicks = 0;               // 喝药持续帧
        bool _mine;                       // 挖矿砍树模式（掘进机）
        int _mineTick = 0;                // 挖矿节奏
        int _mineTarget = 0;              // 挖面前哪一格: 0=脚下 1=正面 2=上方
        int _mineDir = 0;               // 挖矿方向: 0=垂直下挖 1=左直挖 2=右直挖 3=左下斜挖 4=右下斜挖（面板方向盘可热切换）
        int _manualMineDir = 0;         // 用户手动方向（命令/启动参数设定）。锁矿引导只临时覆盖，挖完当前矿后恢复——防"方向乱跑"（用户实报）
        bool _mineSnake = false;        // 自动蛇形换向（面板开关，默认关=固定方向挖到底）
        int _mineDepth = 0;               // 已下挖格数（阶段0计数，到深度转横向）
        int _mineRun = 0;                 // 当前横向挖掘已推进格数（换向阈值）
        int _mineDrop = 0;                // 换向后下移格数（蛇形下降扫描矿层）
        int _minePause = 0;               // 挖后停留帧数（等掉落物生成+服务器自动拾取）
        float _mineStartY = 0;            // 下挖起点 y（真实下潜格数 = (myY-起点)/16）
        int _mineStall = 0;               // 下挖停滞计数（深度连续不变累计，200 tick=10 秒无进展强制转横向）
        float _mineLastY = 0;             // 上次挖帧的 y（下落检测：0.2s 掉 >80px = 掉坑，暂停挖帧等站稳）
        float _spawnPX = 0, _spawnPY = 0; // 出生点像素坐标（WorldInfo 解析，掉出世界后传送回来用）
        int _cmdMoveDir = 0, _cmdMoveLeft = 0;   // 定向移动命令（向左走/向右走 N 秒）：方向 + 剩余 tick
        internal int _mineDepthLimit = 80;         // 垂直下挖深度上限（格，--minedepth 可配，默认 80 转横向）
        internal int _oreScanRange = 20;           // 矿脉扫描范围（格，--scanrange 可配，默认 ±20）
        int _mineWidth = 3;               // ★ 挖矿破坏宽度（面前列数，默认 3 可调：命令"宽度 N"或悬浮窗，clamp 1-7）
        float _mineStuckX = 0;            // ★ 挖矿卡墙检测：3 秒位移 <4px 且服务器在动 → 本地 Map 误导 → 全量跟随服务器
        bool _walkBreak = false;          // ★ 散步破坏模式（用户要求 2026-08-13）：开=撞墙挖穿阻挡方块；关=换向不破坏（默认）
        List<(int X, int Y)> _blastQueue = new();  // 范围破坏队列：待批量 KillTile 的格子
        int _handSlot = 0;                // 当前手持槽（跨帧保持，服务器才认为拿着工具）
        string _followName = null;        // 跟随目标玩家名（聊天命令控制）
        // 玩家追踪: pid -> (名字, x, y)，用于跟随/传送
        Dictionary<int, (string Name, float X, float Y, int Ticks)> _players = new();  // Ticks=最后坐标更新时间(ms)，0=从未收到(视野外/未知)
        int _myPid = -1;                  // 自己的玩家槽位（传送包用）
        float _srvX = 0f, _srvY = 0f;     // 服务器最近广播的自己位置（落地判定参考——服务器说悬空就不站）
        // ★ 瞬移目标（全模式世界底守卫/传送命令共用）：SendTeleport(65) 被 TShock 拦（实测无效），
        //   改走【本地瞬移 + PlayerUpdate 发包】——反编译 MessageBuffer.cs case 13 实锤：服务器无条件
        //   接受包内 position（无 Bouncer 校验），bot 本地改坐标下一帧发包即完成瞬移，无需服务器配合。
        (float X, float Y)? _tpTarget = null;
        // ═══ 服务器物理移植：持久状态（跨 tick，服务器在包间持续积分，速度不能每 tick 重置）═══
        float _vx = 0f, _vy = 0f;         // 持久速度（本地 3 子步进结果，发包时发给服务器作积分起点）
        int _jump = 0;                    // 跳跃剩余帧（官方 jump 计数器，jumpHeight=15）
        bool _jumpCanPress = true;        // 跳跃边沿：起跳后需松开再按（防官方 autoJump 落地连跳）
        bool _jumpHeld = false;           // 本 tick 实际按住 controlJump 位（发包用，服务器侧同步跳跃）
        bool _grounded = false;           // 上一子步落地状态（PhysicsStep 返回值）
        // A* 寻路状态
        // ★ 跟随增强（审查修复 2026-08-12）：
        bool _followStopped = false;      // 滞回：已贴身站定（需 dist>3.5格 才重新追，防阈值抖动抽搐）
        float _followOffsetX = 0f;        // 多 bot 跟随散布偏移（按目标名哈希 ±16px，防完全重叠）
        // ═══ 破坏光环（2026-08-13 用户新功能）：破坏坐标【以中心玩家自身为圆心】向外延伸（半径 R 圆内），
        //   bot 无需在玩家身边——伪造客户端代替玩家发 KillTile（"破坏坐标在我的身上"）═══
        bool _auraMode = false;           // 光环模式开关
        float _auraRadius = 5f;           // 光环半径（格，玩家圆心到破坏圆的半径）
        // ── 面板状态上报 ──
        public string Name => _name;
        string _serverName = "server";      // 服务器名（--server 传入，STATE 上报用）
        List<int> _buffs = new();           // 玩家 buff（type=50 解析）
        string _mode = "idle";              // 当前模式: heal/mine/attack/follow/pickup/walk/idle
        string _targetText = "";            // 目标描述（跟随玩家名/NPC坐标/物品号）
        object _stateLock = new();          // 状态同步锁（stdin 线程改模式，KeepAlive 读）
        readonly WorldMap _map = new();     // 本地世界地图（每个 Bot 独立实例，多 Bot 并发不互相污染）
        // 服务器真实槽位（SSC 下客户端声明被拒，服务器回传真实值 → 面板显示真实）
        Dictionary<int, int> _serverSlots = new();
        string _user = "", _pass = "";    // SSC 登录账号（登录后声明才生效）
        volatile bool _quit = false;      // 面板单 bot 停止标志
        public void RequestQuit() => _quit = true;
        bool _sscDetected = false;        // WorldInfo 检测到的 SSC 标志

        // 物品 ID → 名称（内置关键物品，未知显示 ID）
        static readonly Dictionary<int, string> ItemNames = new()
        {
            {4956, "天顶剑"}, {757, "泰拉之刃"}, {272, "恶魔镰刀"}, {188, "治疗药水"},
            {1, "铁镐"}, {10, "铁斧"}, {472, "木平台"},
            {556, "神圣头盔"}, {557, "神圣板甲"}, {558, "神圣护腿"},
            {22, "铁锭"}, {3, "木材"}, {2, "火把"}, {8, "泥块"}
        };
        // buff ID → 名称（常见几个，未知显示 ID）
        static readonly Dictionary<int, string> BuffNames = new()
        {
            {1, "黑曜石皮肤"}, {2, "再生"}, {3, "迅捷"}, {5, "铁皮"},
            {6, "夜视"}, {7, "光芒"}, {87, "战利品"}
        };

        public Bot(string host, int port, string name, int chatIntervalSec = 0, bool walk = true, bool attack = false,
                   int weaponId = 4956, int helmetId = 556, int chestId = 557, int legsId = 558,
                   bool mine = false, int pickaxeSlot = 8, string serverName = "server",
                   string user = "", string pass = "", int mineDir = 0, bool lockOre = true, bool snake = false)
        {
            _name = name;
            _serverName = serverName;
            _user = user;
            _pass = pass;
            _mineSnake = snake;
            _sscDetected = false;
            _chatInterval = chatIntervalSec * 20; // 转 tick (50ms/帧)
            _walk = walk;
            _attack = attack;
            _mine = mine;
            _mineDir = mineDir;
            _manualMineDir = mineDir;   // 启动参数方向 = 手动方向（锁矿挖完矿后恢复用）
            _mineLockOre = lockOre;
            _mineTick = MainRand.Next(8);
            _weaponId = weaponId;
            _helmetId = helmetId;
            _chestId = chestId;
            _legsId = legsId;
            // 背包方案：槽0=主武器，槽1/2=备用武器，槽3=治疗药水，槽8=镐(挖矿) 槽9=斧(砍树)，其余材料
            _inventory = new[]
            {
                weaponId,   // 0 主武器（天顶剑 4956）
                757,        // 1 泰拉之刃（备用）
                272,        // 2 恶魔镰刀（备用）
                188,        // 3 治疗药水（自动喝药）188=Healing Potion
                22,         // 4 铁锭
                3,          // 5 木材
                2,          // 6 火把
                8,          // 7 泥块
                1,          // 8 铁镐（挖矿）1=Iron Pickaxe（官方 ItemID）
                10,         // 9 铁斧（砍树）10=Iron Axe（官方 ItemID）
                472,        // 10 木平台（自动搭路）472=Wood Platform
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, // 11-19
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, // 20-29
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, // 30-39
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, // 40-49
            };
            _invStack = new int[50];
            for (int si = 0; si < _inventory.Length && si < 50; si++) _invStack[si] = _inventory[si] > 0 ? 1 : 0;
            if (_inventory[3] > 0) _potionSlot = 3;
            _chatMsgs = new[]
            {
                "Hello everyone!", "Anyone here?", "Nice world!",
                "beep boop", "Testing 123", "GLHF!"
            };
            Console.WriteLine($"[Bot] 连接 {host}:{port} ...");
            try
            {
                _tcp = new TcpClient();
                _tcp.Connect(host, port);
                _ns = _tcp.GetStream();
                _bw = new BinaryWriter(_ns);
                _br = new BinaryReader(_ns);
            }
            catch (Exception ex)
            {
                // 连接失败不要抛未处理异常崩溃（之前面板看到 code=0xE0434352 反复重启）
                // 输出中文原因后正常退出
                string reason = ex.InnerException?.Message ?? ex.Message;
                Console.WriteLine($"[Bot] ❌ 连接 {host}:{port} 失败: {reason}");
                Console.WriteLine($"[Bot] 请检查：服务器是否启动、端口是否开放（防火墙/监听）、地址是否正确");
                Environment.Exit(2);
            }
        }

        // 发送聊天消息: LoadNetModule(82) + Text 模块(1) = String命令 + String消息
        void SendChat(string message)
        {
            try
            {
                using var ms = new MemoryStream();
                using var bw = new BinaryWriter(ms, Encoding.UTF8, true);
                bw.Write((ushort)1);                 // Net Module ID: Text
                Proto.WriteString(bw, "");           // Chat Command ID (空 = 直接聊天)
                Proto.WriteString(bw, message);      // Chat Message
                Proto.SendPacket(_bw, 82, ms.ToArray());
            }
            catch { }
        }

        // 声明一个槽位的物品: PlayerSlot(5) 包
        // 1.4.5.6 格式(TShock 解析): plr(1) + slot(Int16) + stack(Int16) + prefix(byte) + type(Int16) + flags(byte)
        void SendItemSlot(byte pid, short slot, short type, short stack = 1, byte prefix = 0)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, true);
            bw.Write(pid);          // Player ID
            bw.Write(slot);         // 槽位 (0-49 背包, 50=头盔 51=胸甲 52=腿甲 53-57=饰品)
            bw.Write(stack);        // 堆叠数
            bw.Write(prefix);       // 词缀 0=无
            bw.Write(type);         // 物品 ID
            bw.Write((byte)0);      // flags (favorited/blocked)
            Proto.SendPacket(_bw, 5, ms.ToArray());
        }

        // 进服后声明一套装备：武器放背包槽0（攻击用 selectedItem=0），防具穿到装备槽
        void SendEquipment(byte pid)
        {
            if (_weaponId > 0) SendItemSlot(pid, 0, (short)_weaponId, 1);
            if (_helmetId > 0) SendItemSlot(pid, 50, (short)_helmetId);
            if (_chestId > 0)  SendItemSlot(pid, 51, (short)_chestId);
            if (_legsId > 0)   SendItemSlot(pid, 52, (short)_legsId);
            Console.WriteLine($"[{_name}] 🎽 装备声明: 武器={_weaponId} 头盔={_helmetId} 胸甲={_chestId} 腿甲={_legsId}");
        }

        // 声明整个背包：槽 0-49 的物品（材料类堆 99，武器/药水 1）
        void SendInventory(byte pid)
        {
            int filled = 0;
            for (int i = 0; i < _inventory.Length; i++)
            {
                // ★ 槽 1/2：不声明备用武器（会覆盖 SSC 铜镐/铜斧 → "拿刀挖矿"）——改为升级成铁镐/铁斧！
                //   SSC 角色初始槽1=铜镐/槽2=铜斧（镐力低，深层/地狱墙挖不动 → 挖矿卡死，实测 DirW2）。
                //   服务器接受槽1 声明（之前声明槽1=天顶剑被接受=拿刀实锤）→ 声明铁镐=升级工具。
                if (i == 1) { SendItemSlot(pid, 1, 1, 1); filled++; continue; }    // 槽1=铁镐(1)
                if (i == 2) { SendItemSlot(pid, 2, 10, 1); filled++; continue; }   // 槽2=铁斧(10)
                int type = _inventory[i];
                if (type <= 0) continue;
                short stack = (short)(i == 3 ? 20 : (i >= 4 && i < 8 ? 99 : (i == 10 ? 99 : 1))); // 药水20瓶，材料/平台99，武器/工具1
                SendItemSlot(pid, (short)i, (short)type, stack);
                filled++;
            }
            // ★ 补发最后槽位 (989) 空包 → TShock 标记 HasSentInventory（客户端就绪）
            // 否则 TShock 认为客户端未发完背包，不发世界地图数据
            SendItemSlot(pid, 989, 0, 0);
            Console.WriteLine($"[{_name}] 🎒 背包声明: 填了 {filled} 个槽位 + 就绪标记(989), 主武器槽0, 药水槽{_potionSlot}, 镐槽8");
        }

        // 挖掉一个方块: Modify Tile(17) Action=KillTile（flags=2 damage，实测能挖掉+掉落物广播）
        void SendKillTile(int tileX, int tileY)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, true);
            bw.Write((byte)0);
            bw.Write((short)tileX);
            bw.Write((short)tileY);
            bw.Write((short)2);  // flags=2 damage（服务器 flag12=(flags==1)=false → 真挖+掉物）
            bw.Write((byte)0);
            Proto.SendPacket(_bw, 17, ms.ToArray());
        }

        // 下挖深度检查：达到 _mineDepthLimit 格转横向（默认 80，可 --minedepth 配置）；深度停滞超 10 秒强制转横向
        void CheckMineDepthDone(float myY)
        {
            // ★ 绝对深度守卫：接近世界底（地狱之下 400px）→ 强制退出挖矿 +【传送回出生点】。
            //   ⚠️ 原实现只"转横向/退出挖矿"：bot 掉出世界底后没有重生机制，在虚空一直下落
            //   （实测 Bot_1~4 y=6-8万，世界高仅 19200px）。必须传回出生点让 bot 重生。
            if (_map.Map != null && myY > _map.Height * 16f - 400f)
            {
                _mine = false; _walk = true; _attack = false;
                _mineLockOre = false; _oreTarget = null;
                _mineDepth = 0; _mineRun = 0; _mineStartY = 0; _mineStall = 0;
                // ★ 传回出生点（Teleport 包 + 本地直接跟随，服务器位置包会拉回确认）
                if (_spawnPX > 0 && _spawnPY > 0)
                {
                    SendTeleport(_spawnPX, _spawnPY);
                    Console.WriteLine($"[{_name}] ⛏️ 接近世界底（y={myY:F0}），传送回出生点 ({_spawnPX:F0},{_spawnPY:F0})");
                }
                else
                    Console.WriteLine($"[{_name}] ⛏️ 接近世界底（y={myY:F0}），强制退出挖矿");
                return;
            }
            if (_mineStartY <= 0) return;
            int d = (int)((myY - _mineStartY) / 16f);
            if (d >= _mineDepthLimit)
            {
                _mineDir = _manualMineDir == 0 ? 1 : _manualMineDir; _mineDepth = 0; _mineRun = 0; _mineStartY = 0; _mineStall = 0;
                _mineLockOre = false; _oreTarget = null;   // ★ 转横向后关锁矿，防 GuideToOre 拉回垂直下挖
                Console.WriteLine($"[{_name}] ⛏️ 下挖完成（{_mineDepthLimit}格），进入{( _mineDir == 1 ? "左直挖" : _mineDir == 2 ? "右直挖" : "横向")}");
            }
            else if (d == _mineDepth)
            {
                // 深度连续不变：累计停滞。原实测下挖约 3.5 格/10s，3 秒内必有深度变化，200 tick(10s) 不误伤
                if (++_mineStall >= 200)
                {
                    _mineStall = 0;
                    _mineDir = _manualMineDir == 0 ? 1 : _manualMineDir; _mineDepth = 0; _mineRun = 0; _mineStartY = 0;
                    _mineLockOre = false; _oreTarget = null;   // ★ 同上
                    Console.WriteLine($"[{_name}] ⛏️ 下挖停滞（10秒无进展），强制转横向");
                }
            }
            else _mineStall = 0;
            _mineDepth = d;
        }

        // 范围破坏：加入待破坏格子（去重+边界）
        // ★ 最终简化（用户点醒：bot 只是发包器，不存在"卡死"，只有"漏发包"）：
        //   force（挖矿）=【无条件入队发 KillTile】，不检测本地 Map——本地 Map 可能把服务器
        //   实心墙标成空气（广播延迟），若检测跳过 → KillTile 不发 → 墙永远挖不掉 → bot 位置不动。
        //   无条件发：服务器对空气格忽略（无害）、对实心格挖掉（有效）→ 永远在推进。
        //   这就是 T6 实测通过（x+424px + 拾取 #150）的版本逻辑。
        void AddBlast(int tx, int ty, bool force = false)
        {
            if (tx < 0 || ty < 0 || tx >= _map.Width || ty >= _map.Height) return;
            if (!force && _map.Map != null && _map.Map[tx, ty] != 2) return; // 非挖矿：只挖实心(Map==2)，空气/未知跳过
            // force 挖矿：无条件入队（服务器自己判断挖不挖）
            foreach (var b in _blastQueue)
                if (b.X == tx && b.Y == ty) return;   // 去重
            _blastQueue.Add((tx, ty));
        }

        // ★ 面前 3 列全高 force 挖掘（直挖/斜挖水平帧/跟随掘进共用）——根治"洞壁在扫描范围外 → 队列空 → 卡死"
        //   范围 = 物理碰撞检测范围（TileCollision v2=(x+20)/16+2 → 面前 3 格；碰撞盒 42px）。
        //   ★ 关键 1：从【面前 1 列】开始扫（右挖 dx 1..3、左挖 dx -3..-1），【绝不挖站格列 dx=0】。
        //   ★ 关键 2：dy -1..1（头顶上一格保险 ~ 脚底格），【绝不挖站格行 cgy+2/+3】——
        //     挖了站格行 → bot 每走一格脚下被挖空 → 下陷一格 = "直挖变 45° 斜下挖穿"（实测 y 4950→23202）。
        //   force=true 无条件入队：对空气格服务器忽略（无害）、对实心格挖掉（有效）→ 队列永不为空 → 永在推进。
        void MineFace(int cgx, int cgy, int walkDir)
        {
            _blastQueue.Clear();
            // ★ 破坏宽度可调（用户要求 2026-08-13，默认 3 列）：面前 _mineWidth 列全高 force
            int w = _mineWidth;
            int dx0 = walkDir >= 0 ? 1 : -w, dx1 = walkDir >= 0 ? w : -1;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = dx0; dx <= dx1; dx++)
                    AddBlast(cgx + dx, cgy + dy, true);
        }

        // ★ 挖矿区块保障：挖矿时每 20 tick 主动请求 bot 周围区块（官方客户端移动时会持续
        //   请求视野区块；bot 只在进服请求 3×3 → 移动后新区块未下发 → 目标格 KillTile 被拒）。
        //   ⚠️ 修复坐标换算 bug：原 `sx=(cx+dx*16)/200` 里 cx 是 tile 坐标，dx*16 只偏移 ±16..48 tile
        //   （远小于区块宽 200）→ 请求的区块索引几乎不变 = 永远请求同一个区块，移动后新区块拉不到。
        //   现在 dx/dy 直接作【区块索引偏移】，请求目标区块中心 tile 坐标。
        void RequestMineSections(float myX, float myY)
        {
            if (--_sectionReqTick > 0) return;
            _sectionReqTick = 20;   // 1 秒一组
            int cx = (int)(myX / 16f), cy = (int)(myY / 16f);
            int secX = cx / 200, secY = cy / 150;
            // 请求面前 3 列 + 周围一圈区块（dx/dy = 区块索引偏移；-1..3 覆盖面前方向）
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 3; dx++)
                {
                    int sx = secX + dx, sy = secY + dy;
                    if (sx < 0 || sy < 0 || sx >= _map.LoadedSec.GetLength(0) || sy >= _map.LoadedSec.GetLength(1)) continue;
                    if (_map.LoadedSec[sx, sy]) continue;   // 已加载不重复请求
                    // 请求区块中心 tile（服务器按 tile 坐标换算区块，下发该区块 TileSendSection）
                    SendSectionRequest(sx * 200 + 100, sy * 150 + 75);
                }
        }

        // 请求区块（★ 节流重试：每 10 tick 最多请求 1 个，绝不永久标记——区块下发后 LoadedSec=true 自动停止）
        void RequestSection(int tx, int ty)
        {
            if (tx < 0 || ty < 0) return;
            if (--_sectionReqTick > 0) return;
            _sectionReqTick = 10;
            SendSectionRequest(tx, ty);
        }

        // 请求指定 tile 所在的区块地图（服务器广播 TileSection → 本地 Map/TypeMap 更新）
        // 包格式: tileX(Int32) + tileY(Int32) + removeExtra(byte)——与进服时请求 3x3 出生点区块一致
        void SendSectionRequest(int tx, int ty)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, true);
            bw.Write(tx);
            bw.Write(ty);
            bw.Write((byte)0);
            Proto.SendPacket(_bw, 8, ms.ToArray());
        }

        // 每帧从队列发 n 个 KillTile（分散发包防服务器 Spam 限速/踢）
        void FlushBlast(int n)
        {
            int sent = 0;
            while (_blastQueue.Count > 0 && sent < n)
            {
                var (bx, by) = _blastQueue[0];
                _blastQueue.RemoveAt(0);
                // ★ 跳过本地已知空气格（Map==1）：KillTile 对空气格无害但浪费发包配额。
                //   ★ 关键：MineFace 遍历顺序 dy=-1(头顶空气)→0(身体)→1(脚底实心墙)，
                //     实心墙排在队尾 → 每帧 FlushBlast(n) 发不满就被下一帧 MineFace Clear 丢弃
                //     → 墙永远挖不掉 → 物理撞墙卡死（实测 G_0 卡 1 格高台阶墙 4+ 秒）。
                //     跳过空气格 → 实心/未知格全部发出 → 墙被挖掉 → 推进。
                if (_map.Map != null && bx >= 0 && by >= 0 && bx < _map.Width && by < _map.Height && _map.Map[bx, by] == 1)
                    continue;
                // ★ 诊断：记录发送目标（挖不动排查用，20 tick 节流）
                if (--_blastLogTick <= 0) { _blastLogTick = 20; Console.WriteLine($"[{_name}] 💥 KillTile→({bx},{by}) 本地Map={(_map.Map != null ? _map.Map[bx, by] : -1)}"); }
                SendKillTile(bx, by);
                // ★ 挖掉后本地地图标空气：物理下落的落地检测用 _map.IsSolid 判断脚下，
                //   不标空气则已挖空的脚下还被当实心 → bot 永远"落地"卡在原地不下潜
                //   同时清 TypeMap（否则挖掉的矿还被视为矿物 → 锁矿重复锁定已挖位置）
                // ⚠️ 已知取舍：无条件标空气——若硬物需要多段伤害（KillTile 一次挖不掉），
                //   本地会短暂穿模，依赖服务器广播 TileSection/坐标拉回修正；多数方块一次破坏，无实际影响
                if (_map.Map != null && bx >= 0 && by >= 0 && bx < _map.Width && by < _map.Height)
                {
                    _map.Map[bx, by] = 1;
                    _map.TypeMap[bx, by] = 0;
                }
                sent++;
            }
        }

        // 拾取地上物品: ItemDrop(21) 客户端→服务器 —— Terraria 服务器不自动拾取，必须主动发包声明
        // 格式（与服务器广播一致的完整物品数据）: itemId + pos + vel + stack + prefix + noDelay + type
        void SendPickup(int itemId, (float X, float Y, float VX, float VY, short Stack, byte Prefix, byte NoDelay, short Type) it)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, true);
            bw.Write((short)itemId);
            bw.Write(it.X); bw.Write(it.Y);
            bw.Write(it.VX); bw.Write(it.VY);
            bw.Write(it.Stack);
            bw.Write(it.Prefix);
            bw.Write((byte)1);  // noDelay: 立即拾取
            bw.Write(it.Type);
            Proto.SendPacket(_bw, 21, ms.ToArray());
        }

        // 主动拾取附近掉落物（10 格内）——发拾取包后返回 true（调用方延长停留等服务器拾取）
        bool TryPickupNearby(byte pid, float myX, float myY)
        {
            if (_items.Count == 0) return false;
            int pId = -1; float pBest = 6f * 16f;   // 6 格（96px < Bouncer 128px 拾取校验）
            foreach (var kv in _items)
            {
                float dx = kv.Value.X - myX, dy = kv.Value.Y - myY;
                float d = (float)Math.Sqrt(dx * dx + dy * dy);
                if (d < pBest) { pBest = d; pId = kv.Key; }
            }
            if (pId >= 0)
            {
                var pit = _items[pId];
                SendPickup(pId, pit);          // type 21: 声明拾取（服务器 reservedFor=bot）
                SendItemTurnToAir(pId);        // type 151: 物品从服务器世界消失（缺这步物品永远留地上）
                AddItemToInventory(pid, pit.Type, pit.Stack, pit.Prefix);  // 客户端权威：物品进自己背包+广播
                _items.Remove(pId);
                Console.WriteLine($"[{_name}] 🧺 拾取 #{pId} {ItemName(pit.Type)}×{pit.Stack} 距离={pBest / 16f:F1}格");
                return true;
            }
            return false;
        }

        // 打怪: NpcStrike(28) 客户端→服务器 —— 服务器执行 StrikeNPC(damage, knockback, direction, crit)
        // 格式: npcId(Int16) + damage(Int16) + knockback(Single) + direction(byte, 服务器-1) + crit(byte)
        // ★ 不能用 type 24 (NpcItemStrike)：TShock 直接拦截（"vanilla client never sends it"，当作弊包）
        // ★ direction 固定写 2（服务器 ReadByte()-1 = 1 右）——还原原始已验证行为：
        //   按 facing 动态写 0/2 疑似触发 TShock Bouncer 对 NpcStrike 的校验异常 → 攻击无伤害判定（"空手攻击"）
        void SendNpcStrike(int npcId, int damage = 200)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, true);
            bw.Write((short)npcId);
            bw.Write((short)damage);  // 伤害（天顶剑 190+）
            bw.Write(6f);             // knockback
            bw.Write((byte)2);        // direction: 服务器 ReadByte()-1 → 1（右）
            bw.Write((byte)0);        // crit
            Proto.SendPacket(_bw, 28, ms.ToArray());
        }

        // 拾取完成：物品从世界消失（TurnToAir）——真实客户端拾取流程的最后一步
        void SendItemTurnToAir(int itemId)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, true);
            bw.Write((short)itemId);
            Proto.SendPacket(_bw, 151, ms.ToArray());
        }

        // 客户端权威拾取：物品加进本地背包（合并同类型/空槽），type 5 广播服务器
        void AddItemToInventory(byte pid, short type, short stack, byte prefix)
        {
            if (type <= 0 || stack <= 0) return;
            int slot = -1;
            for (int i = 0; i < 50 && i < _inventory.Length; i++)
                if (_inventory[i] == type && _invStack[i] + stack <= 9999) { slot = i; break; }
            if (slot < 0)
                for (int i = 0; i < 50 && i < _inventory.Length; i++)
                    if (_inventory[i] == 0) { slot = i; break; }
            if (slot < 0) return; // 背包满
            if (_inventory[slot] == 0) { _inventory[slot] = type; _invStack[slot] = stack; }
            else _invStack[slot] += stack;
            SendItemSlot(pid, (short)slot, (short)type, (short)_invStack[slot], prefix);
        }

        // 放置一个方块: Modify Tile(17) Action=PlaceTile(1)
        // 格式: action(1) + tileX(Int16) + tileY(Int16) + flags1(Int16=方块类型) + flags2(byte=style)
        void SendPlaceTile(int tileX, int tileY, ushort tileType, byte style = 0)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, true);
            bw.Write((byte)1);       // Action: PlaceTile（放方块）
            bw.Write((short)tileX);
            bw.Write((short)tileY);
            bw.Write((short)tileType); // Flags1: 方块类型（低8位有效）
            bw.Write(style);           // Flags2: Style
            Proto.SendPacket(_bw, 17, ms.ToArray());
        }

        // 进服后存活模式：定期发 PlayerUpdate(13) 维持在线 + 走动 + 自动锁敌攻击
        // 走动原理：Bot 本地模拟位置（真实客户端就是这么干的——服务器收到包后
        // 会无条件 position=包里的值，所以位置必须自己算），velocity 给步行速度，
        // 服务器物理积分方向与 Bot 一致 → 平滑移动；Y 跟随服务器广播修正（地形）
        // 攻击原理：服务器收到 controlUseItem 位会自动执行武器攻击判定（近战伤害服务器算），
        // 跳跃 = controlJump 位；锁敌靠解析服务器广播的 NpcUpdate(23) 拿 NPC 位置
        void KeepAlive(byte pid, float x, float y, int seconds)
        {
            float myX = x, myY = y;
            _myPid = pid;   // 记录自己槽位（传送包 SendTeleport 用）
            if (_spawnPX <= 0) { _spawnPX = x; _spawnPY = y; }   // 兜底：WorldInfo 出生点未解析时用进服位置
            int maxTicks = seconds * 20; // 50ms/帧 (20 包/秒)
            int walkDir = 0, walkTicksLeft = 0;
            int jumpCooldown = 0;      // 跳跃冷却（防连续跳）
            int atkTicks = 0;          // 攻击计时（打印用）

            for (int tick = 0; tick < maxTicks; tick++)
            {
                try
                {
                    if (_quit) { Console.WriteLine($"[{_name}] 收到退出指令，断开连接"); return; } // 面板单 bot 停止
                    if (!_attack) { _attackWasOn = false; _attackReturning = false; }   // 攻击模式关闭 → 重置边沿/回防区（下次开启重新记录起始点）
                    // ★ 走出世界边界守卫（实测 2026-08-15：Bot_2 光环模式 x=-699 虚空卡死）——
                    //   本地物理 IsSolid 对边界外返回"不阻挡" → 散步/挖矿/光环站定都可能走出地图左右边界
                    //   （y 底部同理，挖矿分支的世界底守卫只覆盖挖矿模式）。任何模式超界 → 传回出生点。
                    if (_map.Map != null && (myX < -100f || myX > _map.Width * 16f + 100f || myY > _map.Height * 16f + 200f))
                    {
                        _mine = false; _attack = false; _walk = true;
                        _mineLockOre = false; _oreTarget = null; _auraMode = false;
                        if (_spawnPX > 0 && _spawnPY > 0)
                        {
                            SendTeleport(_spawnPX, _spawnPY);
                            Console.WriteLine($"[{_name}] 🌐 走出世界边界（x={myX:F0},y={myY:F0}），传送回出生点");
                        }
                        else
                            Console.WriteLine($"[{_name}] 🌐 走出世界边界（x={myX:F0},y={myY:F0}），强制退出当前模式");
                    }
                    // ── 消费服务器包：自己的位置广播 + NPC 位置广播 ──
                    while (_tcp.Available >= 3)
                    {
                        var (t2, p2) = Proto.ReadPacket(_br);
                        if (t2 == 2) { Console.WriteLine("[Bot] ⚠️ 服务器踢出"); return; }
                        if (p2.Length < 5) continue;
                        if (t2 == 13) // PlayerUpdate 广播（所有玩家位置）
                        {
                            try
                            {
                                using var br2 = new BinaryReader(new MemoryStream(p2));
                                byte spid = br2.ReadByte();
                                br2.ReadByte(); // control
                                br2.ReadByte(); // info1
                                br2.ReadByte(); // info2
                                br2.ReadByte(); // info3
                                br2.ReadByte(); // selected item
                                float sx = br2.ReadSingle();
                                float sy = br2.ReadSingle();
                                if (spid == pid)
                                {
                                    // ★ 记录服务器权威位置（落地判定用）：服务器认为 bot 更低（悬空）时
                                    //   本地不站住 → 跟随下落，防止"本地 Map 滞后 → 误判落地 → 停在空中"
                                    _srvX = sx; _srvY = sy;
                                    // ★ 未知区域服务器权威覆盖：本地 Map 在此区域不可信（未知格=不阻挡 →
                                    //   本地物理与服务器必然不一致 → 悬空/空中行走/抽搐）→ 直接全量跟随服务器，
                                    //   不搞死区/纠错。移动输入仍正常发送，服务器物理驱动 bot，广播回来跟随。
                                    if (IsLocalUnknown(myX, myY))
                                    {
                                        myX = sx; myY = sy; _vx = 0f; _vy = 0f;
                                    }
                                    else
                                    {
                                    // ★ 位置同步（服务器物理照抄后）：已知区域本地物理为主驱动（与服务器
                                    //   同算法同输入 → 零漂移），服务器广播只做三类纠错 + 8px 死区：
                                    //   - 死区 8px：偏差 ≤8px 不动作（本地与服务器 60Hz 相位差造成的正常抖动，
                                    //     精确物理下真实偏差应 <4px；8px 死区专防相位抖动抽搐）
                                    //   - a) 贴地借位：服务器 y 比本地高 >8px（服务器认为 bot 已落地/更高，
                                    //     如本地未知区块当空气掉穿）→ 借用服务器地面真相
                                    //   - b) 悬空拉下：服务器 y 比本地低 >8px（服务器认为 bot 悬空/在下落）→
                                    //     跟随服务器下落位置并清垂直速度（防"本地误判落地 → 停在空中"）
                                    //   - c) 大漂移/传送：|Δx|>64 || |Δy|>64（击退/传送/地图变化）→ 全量覆盖
                                    float dy_srv = sy - myY;
                                    if (Math.Abs(myX - sx) > 64f || Math.Abs(dy_srv) > 64f)
                                    {
                                        // c) 大漂移/传送：全量覆盖 + 清速度
                                        myX = sx; myY = sy; _vx = 0f; _vy = 0f;
                                    }
                                    else if (dy_srv > 8f)
                                    {
                                        // a) 贴地借位：服务器认为 bot 更高（已落地/地面真相）→ 借位并清 vy
                                        myY = sy; _vy = 0f;
                                    }
                                    else if (dy_srv < -8f)
                                    {
                                        // b) 悬空拉下：服务器认为 bot 更低（在下落）→ 跟随下落，绝不站住
                                        myY = sy; _vy = 0f;
                                    }
                                    else if (Math.Abs(myX - sx) > 8f)
                                    {
                                        myX = sx;   // 水平大偏差（>8px）→ 覆盖（防穿墙漂移）
                                    }
                                    }
                                }
                                else if (_players.TryGetValue(spid, out var pv)) { pv.X = sx; pv.Y = sy; pv.Ticks = Environment.TickCount; _players[spid] = pv; }
                            }
                            catch { }
                        }
                        else if (t2 == 4 && p2.Length >= 8) // PlayerInfo: 玩家名 → ID 映射
                        {
                            try
                            {
                                using var br2 = new BinaryReader(new MemoryStream(p2));
                                byte spid = br2.ReadByte();
                                br2.ReadByte(); // skin variant
                                br2.ReadByte(); // voice
                                br2.ReadSingle(); // voice pitch
                                br2.ReadByte(); // hair
                                string pname = Proto.ReadString(br2);
                                if (pname.Length > 0 && spid != pid)
                                    _players[spid] = (pname, 0, 0, 0);
                            }
                            catch { }
                        }
                        else if (t2 == 5 && p2.Length >= 8) // PlayerSlot: 服务器真实槽位（登录后 SSC 下发）
                        {
                            try
                            {
                                using var br2 = new BinaryReader(new MemoryStream(p2));
                                byte spid = br2.ReadByte();
                                short slot = br2.ReadInt16();
                                br2.ReadInt16(); // stack
                                br2.ReadByte();  // prefix
                                short type = br2.ReadInt16();
                                if (spid == pid) _serverSlots[slot] = type;
                            }
                            catch { }
                        }
                        else if (t2 == 65 && p2.Length >= 12) // Teleport(65) 服务器权威位置拉回
                        {
                            // ★★ 位置同步的关键通道（反编译 MessageBuffer case13 实锤：服务器从不向
                            //   玩家广播自己的 PlayerUpdate——TrySendData(13,-1,whoAmI) 排除自己）。
                            //   bot 上报位置后被 TShock Bouncer 判定异常（穿墙/超速）时，服务器用
                            //   Teleport(65) 包把玩家【拉回】权威位置。不处理 = bot 永远不知道自己在哪
                            //   → 本地坐标漂移 215 格（实测 Bot_0 本地 y=9574 vs 服务器 y=6134）→
                            //   KillTile 目标格远离服务器 → 挖矿"完全没用"（用户实报）。
                            //   格式（官方 case65）：BitsByte(flags) + Int16(pid) + Vector2(x,y) + Byte + ...
                            try
                            {
                                using var br2 = new BinaryReader(new MemoryStream(p2));
                                byte flags = br2.ReadByte();
                                short spid = br2.ReadInt16();
                                float tx = br2.ReadSingle();
                                float ty = br2.ReadSingle();
                                if (spid == pid)
                                {
                                    _srvX = tx; _srvY = ty;
                                    // ★ 全量覆盖本地位置 + 清速度：服务器权威，本地必须跟随
                                    myX = tx; myY = ty; _vx = 0f; _vy = 0f;
                                    Console.WriteLine($"[{_name}] 📍 服务器拉回位置 ({tx:F0},{ty:F0})");
                                }
                            }
                            catch { }
                        }
                        else if (t2 == 82 && p2.Length >= 6) // LoadNetModule: 聊天广播
                        {
                            try
                            {
                                using var br2 = new BinaryReader(new MemoryStream(p2));
                                ushort modId = br2.ReadUInt16();
                                if (modId == 1) // NetTextModule
                                {
                                    byte author = br2.ReadByte();
                                    if (author != pid) // 跳过自己的消息（防确认回复死循环）
                                    {
                                        string chatText = ReadNetworkTextLenient(br2);
                                        // ★ 传作者名："跟随我/保护我" → 跟随说话者本人（之前解析成默认 lanu，跟错人）
                                        string an = _players.TryGetValue(author, out var ap) ? ap.Name : null;
                                        CheckCommand(chatText, an);
                                    }
                                }
                            }
                            catch { }
                        }
                        else if (t2 == 23) // NpcUpdate: id + pos + vel + flags + ai + type + life
                        {
                            // ★ 已对照 OTAPI 反编译源码核实（decompiled-src/OTAPI/Terraria/MessageBuffer.cs case 23）：
                            //   ai 判断 bitsByte20[k+2]、playerCount bitsByte21[0]、difficulty bitsByte21[2]、
                            //   fullLife bitsByte20[7]、lifeBytes 2=short/4=int/else sbyte —— 与官方 1.4.5 逐位一致。
                            //   此前标注的"疑似位映射不符"经权威源码核对后排除。
                            try
                            {
                                using var br2 = new BinaryReader(new MemoryStream(p2));
                                int nid = br2.ReadInt16();
                                float nx = br2.ReadSingle();
                                float ny = br2.ReadSingle();
                                br2.ReadSingle(); br2.ReadSingle(); // vel
                                br2.ReadUInt16();                  // target
                                byte b20 = br2.ReadByte();
                                byte b21 = br2.ReadByte();
                                for (int k = 0; k < 3; k++)        // ai (bitsByte20[2..4])
                                    if ((b20 & (1 << (k + 2))) != 0) br2.ReadSingle();
                                short ntype = br2.ReadInt16();          // npcType（判断敌对/城镇/小动物）
                                if ((b21 & 1) != 0) br2.ReadByte();    // playerCount
                                if ((b21 & 4) != 0) br2.ReadSingle();  // difficulty
                                int life = -1;
                                if ((b20 & 0x80) != 0) life = 999999;  // fullLife 位
                                else
                                {
                                    byte lm = br2.ReadByte();
                                    life = lm == 2 ? br2.ReadInt16() : lm == 4 ? br2.ReadInt32() : (sbyte)br2.ReadByte();
                                }
                                if (life <= 0 && _npcs.ContainsKey(nid)) _npcs.Remove(nid); // 死亡移除
                                else _npcs[nid] = (nx, ny, life, ntype, Environment.TickCount);
                            }
                            catch { }
                        }
                        else if (t2 == 16 && p2.Length >= 5) // PlayerHp: id + life + maxLife
                        {
                            try
                            {
                                using var br2 = new BinaryReader(new MemoryStream(p2));
                                byte spid = br2.ReadByte();
                                short life = br2.ReadInt16();
                                short maxLife = br2.ReadInt16();
                                if (spid == pid) { _life = life; _maxLife = Math.Max(20, (int)maxLife); }
                            }
                            catch { }
                        }
                        else if (t2 == 21 && p2.Length >= 9) // ItemDrop: id + pos + vel + stack + prefix + noDelay + netId
                        {
                            try
                            {
                                using var br2 = new BinaryReader(new MemoryStream(p2));
                                int iid = br2.ReadInt16();
                                float ix = br2.ReadSingle();
                                float iy = br2.ReadSingle();
                                float ivx = br2.ReadSingle();
                                float ivy = br2.ReadSingle();
                                short istack = br2.ReadInt16();
                                byte iprefix = br2.ReadByte();
                                byte inoDelay = br2.ReadByte();
                                short itype = br2.ReadInt16();
                                _items[iid] = (ix, iy, ivx, ivy, istack, iprefix, inoDelay, itype);
                            }
                            catch { }
                        }
                        else if (t2 == 10) // TileSection: 更新世界地图（A* 用）
                        {
                            _map.UpdateFromSection(p2);
                        }
                        else if (t2 == 50) // PlayerBuff: pid + 循环 UInt16 buffId 直到 0
                        {
                            try
                            {
                                using var br2 = new BinaryReader(new MemoryStream(p2));
                                byte spid = br2.ReadByte();
                                if (spid == pid)
                                {
                                    var bl = new List<int>();
                                    while (br2.BaseStream.Position + 2 <= br2.BaseStream.Length)
                                    {
                                        int bid = br2.ReadUInt16();
                                        if (bid == 0) break;
                                        if (bl.Count < 24) bl.Add(bid);
                                    }
                                    _buffs = bl;
                                }
                            }
                            catch { }
                        }
                    }
                    // 每 120 tick (6秒) 清一次 NPC 表；物品只清远处的（防膨胀）——
                    // ★ 不能整体清空 _items：刚挖的掉落物只在生成时广播一次，清空后服务器不再重播，
                    //    bot 永远不知道掉落物位置 → 捡不到（"拿不了东西"根因）
                    if (tick % 120 == 0)
                    {
                        _npcs.Clear();
                        if (_items.Count > 200)
                        {
                            var farKeys = _items.Where(kv => Math.Abs(kv.Value.X - myX) > 40 * 16 || Math.Abs(kv.Value.Y - myY) > 40 * 16).Select(kv => kv.Key).ToList();
                            foreach (var k in farKeys) _items.Remove(k);
                        }
                    }
                    // ★ 玩家追踪清理（审查修复）：30s 未更新且非跟随目标 → 移除。
                    //   服务器不广播"玩家离开"包（TShock 无对应处理）→ 下线玩家永存 _players →
                    //   跟随已下线玩家 = 坐标永远过期 → 追旧坐标死循环（配合 60s 失联放弃兜底）。
                    if (tick % 600 == 0)
                    {
                        int now = Environment.TickCount;
                        var stalePids = _players.Where(kv => kv.Value.Name != _followName && now - kv.Value.Ticks > 30000).Select(kv => kv.Key).ToList();
                        foreach (var k in stalePids) _players.Remove(k);
                    }

                    // ★★ 全模式世界底守卫（散步/拾取/跟随/攻击/挖矿通用）：
                    //   之前只有挖矿分支有守卫 → 散步/跟随 bot 掉进深谷（出生点右侧天然深谷）→
                    //   本地 Map 谷底未加载（Map==0 不阻挡物理）→ 一路下落穿出世界底 → 虚空永坠
                    //   （实测干净地图 y=77937 vs 世界底 19200px）→ 坐标全乱 = "不跟随/乱跑"。
                    //   反编译实锤：服务器 case13 PlayerUpdate 无条件接受 position（无 Bouncer 校验）
                    //   → 本地改坐标 + 发包即完成瞬移（SendTeleport(65) 被 TShock 拦，改用此方案）。
                    if (_map.Map != null && myY > _map.Height * 16f - 400f)
                    {
                        _mine = false; _walk = true; _attack = false; _followName = null;
                        _mineLockOre = false; _oreTarget = null;
                        _mineDepth = 0; _mineRun = 0; _mineStartY = 0; _mineStall = 0;
                        _vx = 0f; _vy = 0f; _jumpHeld = false;
                        if (_spawnPX > 0 && _spawnPY > 0)
                        {
                            _tpTarget = (_spawnPX, _spawnPY);
                            Console.WriteLine($"[{_name}] 🕳️ 接近世界底（y={myY:F0}），瞬移回出生点 ({_spawnPX:F0},{_spawnPY:F0})");
                        }
                        else
                            Console.WriteLine($"[{_name}] 🕳️ 接近世界底（y={myY:F0}），强制复位");
                    }

                    // ── 决策：喝药 > 攻击 > 拾取 > 散步 ──
                    byte control = 0;
                    int selectedItem = _handSlot;   // 手持槽跨帧保持（挖矿=镐/斧，攻击=0武器）
                    bool busy = false;
                    // 模式标记（STATE 上报用，各分支覆盖）
                    string curMode = "idle";
                    string curTarget = "";

                    // 0) 自动喝药：血量 < 40% 且有药水槽（喝约 2 秒）
                    if (_potionSlot >= 0 && _life > 0 && _life * 100 / Math.Max(_maxLife, 1) < 40)
                    {
                        
                        _healTicks++;
                        selectedItem = _potionSlot;
                        curMode = "heal";
                        curTarget = $"{_life}/{_maxLife}";
                        // 原地喝药：方向位 + useItem
                        control = (byte)((walkDir < 0 ? 4 : 8) | 32);
                        _vx = 0f; _vy = 0f;   // 完全静止意图（服务器物理自行落地）
                        busy = true;
                        if (_healTicks == 1) Console.WriteLine($"[{_name}] 💊 低血自动喝药 ({_life}/{_maxLife}) 药水槽={_potionSlot}");
                        if (_healTicks >= 10) {  _healTicks = 0; }
                    }
                    else {  _healTicks = 0; }

                    // ★★ 破坏光环（2026-08-13 用户澄清后重做）：破坏坐标【以中心玩家自身为圆心】向外延伸
                    //   （半径 R 的圆形区域），bot 无需走到玩家身边——伪造客户端代替玩家发 KillTile，
                    //   "破坏坐标在我的身上"。玩家移动 → 圆心跟随。已破坏的格本地 Map 变空气 → 自收敛不重复。
                    if (!busy && _auraMode)
                    {
                        curMode = "aura";
                        curTarget = $"光环R{_auraRadius:F0}";
                        // ★ 审查修复（2026-08-15）：中心玩家名模糊匹配（复用跟随容错）——精确匹配失败时
                        //   前缀/包含匹配（用户输入大小写/缩写差异），否则"光环 8 LANU"会匹配不到原地等
                        (string Name, float X, float Y, int Ticks)? center = null;
                        foreach (var kv in _players)
                            if (kv.Value.Name == _followName) { center = kv.Value; break; }
                        if (!center.HasValue)
                            foreach (var kv in _players)
                                if (kv.Value.Name.StartsWith(_followName, StringComparison.OrdinalIgnoreCase)
                                    || _followName.StartsWith(kv.Value.Name, StringComparison.OrdinalIgnoreCase))
                                { center = kv.Value; curTarget = $"光环R{_auraRadius:F0}@{kv.Value.Name}"; break; }
                        // ★ 光环手持切镐（审查修复 2026-08-14）：远程 KillTile 按手持工具判定能否破坏
                        int wantSlot = FindToolSlot(false);
                        if (wantSlot >= 0 && wantSlot != _handSlot)
                        {
                            _handSlot = wantSlot;
                            Console.WriteLine($"[{_name}] 🧤 光环手持 -> 槽{_handSlot}（镐）");
                        }
                        if (!center.HasValue)
                        {
                            // 中心玩家不在视野 → 原地等（绝不乱跑）
                            busy = true;
                            control = (byte)(walkDir < 0 ? 4 : 8);
                            _vx = 0f;
                        }
                        else
                        {
                            var ct = center.Value;
                            if (ct.Ticks == 0)
                            {
                                busy = true; _vx = 0f;   // 位置未知，站定等
                            }
                            else
                            {
                                busy = true;
                                // ★ 破坏圆心 = 玩家坐标（bot 在哪儿都行，只负责代替玩家发包）
                                int ccx = (int)(ct.X / 16f), ccy = (int)(ct.Y / 16f);
                                int R = (int)_auraRadius;
                                // 每 3 tick 扫一遍半径 R 圆内：实心格（Map==2）→ 发 KillTile
                                // ★ 审查修复（2026-08-14）：
                                //   ① 只破坏【实心】格——原 `!= 1` 会把【未知格(0)】也入队，玩家在未探索区时
                                //      bot 对未加载区块疯狂发无效 KillTile（服务器不接受，纯刷包）；等区块加载
                                //      后（Map 变 2）自然补破，已破坏格 Map 变空气自收敛。
                                //   ② 降频：tick%3（原 2）+ FlushBlast(20)（原 32）→ 峰值发包 320/s → ~133/s，
                                //      降低 TShock 限流风险（挖矿参考值 100/s）。
                                if (tick % 3 == 0)
                                {
                                    int sent = 0;
                                    for (int dx = -R; dx <= R && sent < 32; dx++)
                                        for (int dy = -R; dy <= R; dy++)
                                        {
                                            if (dx * dx + dy * dy > R * R + R) continue;   // 圆形边界（整数近似+容差）
                                            int tx = ccx + dx, ty = ccy + dy;
                                            if (tx < 0 || ty < 0 || tx >= _map.Width || ty >= _map.Height) continue;
                                            if (_map.Map != null && _map.Map[tx, ty] == 2)   // 只破坏实心（跳过空气/未知）
                                            {
                                                AddBlast(tx, ty, true);
                                                sent++;
                                            }
                                        }
                                    if (sent > 0) { selectedItem = _handSlot; FlushBlast(20); }
                                }
                                // bot 自身站定（原地发破坏包，不用移动）
                                control = (byte)(walkDir < 0 ? 4 : 8);
                                _vx = 0f;
                            }
                        }
                    }

                    if (!busy && _followName != null)
                    {
                        curMode = "follow";
                        curTarget = _followName ?? "";
                        // 跟随模式：朝目标玩家走，保持 3 格距离
                        // ★ Ticks=最后坐标更新时间(ms)。玩家在 bot 视野外时服务器不广播 PlayerUpdate，
                        //   坐标停在初始值 (0,0) 或过期 → 必须视为"位置未知"，绝不能 A* 去 (0,0)（用户实报乱跑）
                        (string Name, float X, float Y, int Ticks)? target = null;
                        foreach (var kv in _players)
                            if (kv.Value.Name == _followName) { target = kv.Value; break; }
                        // ★ 拼写容错（审查修复）：精确匹配失败 → 前缀/包含匹配（用户常把 laun 打成 luan 等，
                        //   实测 21:09 手动输入"跟随 luan"→ 匹配不到 → 原地等待 = "跟随没用"）
                        if (!target.HasValue)
                            foreach (var kv in _players)
                                if (kv.Value.Name.StartsWith(_followName, StringComparison.OrdinalIgnoreCase)
                                    || _followName.StartsWith(kv.Value.Name, StringComparison.OrdinalIgnoreCase))
                                { target = kv.Value; curTarget = _followName + "（模糊匹配 " + kv.Value.Name + "）"; break; }
                        // ★ 名字没匹配上 → 保持 null → 走下方"目标不在线，原地等"分支。
                        //   旧逻辑"跟随最近玩家"会跟错人（5 bot 互追、跟到非目标真人），已删除（用户实报乱跑）
                        if (target.HasValue)
                        {
                            var t = target.Value;
                            int age = Environment.TickCount - t.Ticks;
                            if (age > 60000)
                            {
                                // ★ 目标失联 >60s（下线/传送走/永久不广播）→ 放弃跟随转散步，
                                //   不再永久白等旧坐标（审查修复：原逻辑会蹲在旧坐标等一辈子）
                                Console.WriteLine($"[{_name}] 🚫 目标 {_followName} 失联超过 60 秒，放弃跟随");
                                _followName = null; _followStopped = false; _followOffsetX = 0f;
                                // 不设 busy → 落回散步分支
                            }
                            else if (t.Ticks == 0)
                            {
                                // 目标位置从未同步（视野外）→ 站定等目标进入视野，绝不往 (0,0) 跑
                                curTarget = _followName + "（位置未知，等待进入视野）";
                                control = (byte)(t.X > myX ? 8 : 4);
                                _vx = 0f;
                                busy = true;   // 站定，防止掉进下方挖矿/攻击逻辑
                            }
                            else
                            {
                                // ★ 坐标陈旧（目标静止时不广播：Terraria 服务器只向周围广播【移动中】玩家的
                                //   PlayerUpdate，真人玩家站着不动 → bot 里坐标 8 秒后过期）。
                                //   旧逻辑"过期就站定等待"→ 用户在线站着时 bot 走到一半就停 = "不跟随"（实测）。
                                //   正确做法：继续朝最后已知坐标追——走到身边自然贴身(dist<40 站定)；
                                //   目标真传送走了就走过去扑空，等新广播即可（无害）。
                                if (age > 8000) curTarget = _followName + "（位置陈旧，按最后坐标追）";
                                busy = true;
                                // ★ 站定目标点 = 目标坐标 + 名字哈希散布偏移（±16px，防多 bot 完全重叠）
                                float fx = t.X + _followOffsetX;
                                float dist = (float)Math.Sqrt((fx - myX) * (fx - myX) + (t.Y - myY) * (t.Y - myY));

                            // ★ 站定滞回（防阈值抖动抽搐）：dist<40px 进入站定；站定后需 dist>56px 才重新追
                            const float stopD = 2.5f * 16f, resumeD = 3.5f * 16f;
                            if (dist < stopD && !_followStopped) _followStopped = true;
                            // ★ 修复（逻辑审查 2026-08-15）：原 `else if (!_followStopped) _followStopped = false;`
                            //   恒真且无操作（false 赋 false）——真正的"恢复追踪"在下方 `if (_followStopped && dist < resumeD)`
                            //   的 else 分支（_followStopped = false）里，此行冗余死代码，删除。
                            // （_followStopped 且 dist<resumeD → 保持站定；dist≥resumeD → 下分支重新追）

                            if (_followStopped && dist < resumeD)
                            {
                                // 已到目标身边（滞回内）：面向目标站定
                                control = (byte)(t.X > myX ? 8 : 4);
                                _vx = 0f;
                                
                            }
                            else
                            {
                                _followStopped = false;
                                // ★★ 极简跟随（用户明确要求，2026-08-12）：
                                //   X 轴：朝目标方向走；走不动（面前实心墙/坑壁）→ MineFace 挖穿
                                //   Y 轴：目标明显在上方 → 跳（连跳爬高台/出坑）；跳不动（头顶有墙）→ 挖头顶
                                //   目标在下方 → 物理自然下落/走下坡（无需动作）
                                //   废弃 A* 寻路——A* 把未知格(Map==0)当可走、物理按实心 → 路径"成功"却撞墙冻结（实测）。
                                int dir = fx > myX ? 1 : -1;
                                walkDir = dir;
                                control = (byte)(dir > 0 ? 8 : 4);
                                bool wantJump = t.Y < myY - 20f;   // 目标明显更高 → 跳
                                if (wantJump) jumpCooldown = 3;
                                int cgx = (int)((myX + 8f) / 16f), cgy = (int)((myY + 21f) / 16f);
                                // 先物理走一步（含跳）
                                float bx = myX, by = myY;
                                PhysicsStep(dir, 1f, wantJump, false, ref myX, ref myY);
                                bool moved = Math.Abs(myX - bx) > 1.5f || Math.Abs(myY - by) > 1.5f;
                                // ★ 想跳但没跳起来（myY 没下降 = 头顶被墙压）→ 也要挖头顶，否则困在深坑里
                                //   只靠 moved 判断：bot 跳着水平走（moved=true）但高度上不去 → 永不挖头顶 → 爬不出坑（实测）
                                bool stuckY = wantJump && myY >= by - 2f;
                                if (!moved || stuckY)
                                {
                                    if (_followBreak)   // ★ 跟随破坏开关：开=挖穿阻挡（原行为）；关=纯走不破坏（卡墙站定等目标，地形保持）
                                    {
                                    // X 走不动（撞墙/坑壁）→ 挖面前 3 列挖穿
                                    int fxC = cgx + dir, fyC = cgy;
                                    if (!_map.IsLoaded(fxC, fyC)) RequestSection(fxC, fyC);   // 区块未加载先请求（否则 KillTile 必被服务器拒）
                                    MineFace(cgx, cgy, dir);
                                    // Y 想跳但跳不动（头顶有墙压着）→ 挖头顶 2 行（跳高需头顶空间）
                                    if (stuckY)
                                    {
                                        int d0 = dir > 0 ? 1 : -3, d1 = dir > 0 ? 3 : -1;
                                        for (int dxx = d0; dxx <= d1; dxx++)
                                            for (int dyy = -3; dyy <= -2; dyy++)
                                                AddBlast(cgx + dxx, cgy + dyy, true);
                                    }
                                    selectedItem = _handSlot;
                                    FlushBlast(5);   // 发 KillTile（挖穿坑壁/高台）
                                    }
                                    else
                                    {
                                        // 不破坏模式：走不动就站定（不挖地形），等目标位置变化/下帧重试
                                        _vx = 0f;
                                        if (tick % 200 == 0) Console.WriteLine($"[{_name}] 🚫 跟随被地形阻挡（不破坏模式），站定等待 pos=({myX:F0},{myY:F0})");
                                    }
                                }
                                // moved==true：走动了，无需动作，下帧继续追
                            }
                        }
                        }   // ★ 闭合 if(target.HasValue)——缺失的闭合（修复 CS8641 else 悬空）
                        else
                        {
                            busy = true; // 目标不在线，原地等
                            control = (byte)(walkDir < 0 ? 4 : 8);
                            _vx = 0f;
                        }
                    }

                    if (!busy && _mine)
                    {
                        // ★ 挖矿区块保障：持续请求 bot 周围区块（防面前格区块未加载 → KillTile 全被拦）
                        RequestMineSections(myX, myY);
                        // ★ 世界底守卫（全方向）：任何挖矿方向接近世界底 → 强制退出挖矿。
                        //   原实现只在垂直下挖分支调用 CheckMineDepthDone → 横向挖矿（左/右直挖）
                        //   挖穿世界底掉出世界（实测 y=62479，世界高仅 19200px，用户实报"挖矿完全没用"）
                        if (_map.Map != null && myY > _map.Height * 16f - 400f)
                        {
                            _mine = false; _walk = true; _attack = false;
                            _mineLockOre = false; _oreTarget = null;
                            _mineDepth = 0; _mineRun = 0; _mineStartY = 0; _mineStall = 0;
                            if (_spawnPX > 0 && _spawnPY > 0)
                            {
                                SendTeleport(_spawnPX, _spawnPY);
                                Console.WriteLine($"[{_name}] ⛏️ 挖矿接近世界底（y={myY:F0}），传送回出生点");
                            }
                            else
                                Console.WriteLine($"[{_name}] ⛏️ 挖矿接近世界底（y={myY:F0}），强制退出挖矿");
                        }
                        else
                        {
                        // 挖矿状态机：
                        //   阶段0: 垂直下挖 24 格（逐格挖脚下，服务端重力自然拉玩家下落）
                        //   阶段1/2: 左右横向挖——贴脸挖面前格，挖一格走一格；换向时下移 1 格
                        //            （蛇形下降扫描矿层，避免原路返回空转）
                        // ★ 核心原则（修复位置漂移）：目标格永远在交互距离内（面前 1 格/脚下 1 格），
                        //   前进只发生在成功挖掉目标格之后（每挖周期推进 1 格=16px）；
                        //   非挖帧 vx=0、不本地模拟下落——位置由服务端广播修正，不漂移
                        busy = true;
                        curMode = "mine";
                        // ★ 锁定矿物：扫描周围矿脉并引导挖掘方向（覆盖手动方向，挖到后自动锁下一个）
                        if (_mineLockOre)
                        {
                            ScanOre(myX, myY);
                            GuideToOre(myX, myY, ref _mineDir);
                        }
                        curTarget = _oreTarget.HasValue && _mineLockOre
                            ? $"🔒矿#{_map.TypeMap[_oreTarget.Value.X, _oreTarget.Value.Y]}@({_oreTarget.Value.X},{_oreTarget.Value.Y})"
                            : _mineDir switch
                            {
                                1 => "左直挖", 2 => "右直挖", 3 => "左下斜挖", 4 => "右下斜挖", _ => "垂直下挖"
                            };
                        // 按方向定 walkDir（斜挖=水平分量方向，垂直=0）
                        walkDir = _mineDir switch
                        {
                            1 or 3 => -1,   // 左 / 左下斜
                            2 or 4 => 1,    // 右 / 右下斜
                            _ => 0          // 垂直
                        };
                        // ★ 持续手持工具：挖矿=镐，砍树时切斧——跨帧保持。
                        //   ★ 只改 _handSlot（selectedItem 由 control 包 type13 自动带，见发包处）——
                        //     不再 SendItemSlot 重新声明槽位！SSC 下会覆盖角色槽位（槽1 铜镐被改成武器
                        //     → 手持刀挖矿，用户实报）；且声明槽8=铁镐 SSC 不接受 → 手持空 → KillTile 被拒
                        int wantSlot = FindToolSlot(false);
                        if (wantSlot != _handSlot)
                        {
                            _handSlot = wantSlot;
                            Console.WriteLine($"[{_name}] 🧤 手持工具 -> 槽{_handSlot}");
                        }
                        _mineTick++;
                        // ★ 下落检测：非主动下落时 0.2s 内 y 降 >25px = 掉坑/竖井。
                        //   ★【重要修复】_falling【不能】暂停挖帧！目标格每帧都从当前 myX/myY 重算
                        //     （tX/tY 不用旧值），不存在"追着下落"问题；反而 bot 处于下落状态
                        //     （出生点被挖烂的坑/斜坡）时 _falling 恒 true → 挖帧永不执行 →
                        //     AddBlast/兜底全不执行 → 队列空 → KillTile 一个不发 → "挖矿完全没用"
                        //     （用户实报）。现在只保留检测（面板上报用），挖帧固定每 4 tick 执行：
                        //     下落中挖面前空气格无害（服务器忽略），落地后自然挖到实心。
                        bool _falling = _mineDir != 0 && _mineDrop <= 0 && _mineLastY > 0 && (myY - _mineLastY) > 25f;
                        _mineLastY = myY;
                        if (_mineTick % 4 == 0) // 挖帧 0.2s（原 0.4s：撞墙等待减半，横挖更快）
                        {
                            int tX, tY;
                            if (_mineDir == 0)
                            {
                                // 阶段0: 垂直下挖——每帧挖站格 + 尝试下落。
                                // 服务器客户端权威位置：必须上报新 y + 匹配 vy，否则玩家永不下落。
                                // 挖掉站格 → 服务器接受下落 1 格 → 下帧挖新站格 → 循环下潜；
                                // 落到实心（穿墙）→ 服务器拒绝 → 广播拉回 → 站稳后继续挖。
                                if (_mineStartY == 0) _mineStartY = myY;
                                tX = (int)((myX + 8) / 16f);
                                tY = (int)(myY / 16f);
                                // ★ 范围破坏：站格为中心向下挖 3x4 竖井（dy 0..3 = 站格+脚下3格）
                                //   玩家盒 42px 高，脚底 (myY+42)/16 = 站格+3 → 必须挖到 tY+3，
                                //   否则落地检测脚所在格仍实心 → 永远"落地"卡死不下潜（实锤 footTy=450 卡）
                                _blastQueue.Clear();
                                for (int dx = -1; dx <= 1; dx++)
                                    for (int dy = 0; dy <= 3; dy++)
                                        AddBlast(tX + dx, tY + dy, true);
                                // 挖帧只 KillTile 不瞬移位置——下落由非挖帧物理（vy 累积+落地检测）驱动，
                                // 位移=速度（服务器物理积分一致），不再 16px 跳格触发传送判定
                                CheckMineDepthDone(myY);  // 80 格转横向 / 停滞 10s 强制转（含 _mineStartY==0 守卫）
                            }
                            else if (_mineDir == 1 || _mineDir == 2)
                            {
                                // 左/右直挖——固定方向（默认不自动换向；_mineSnake 开才蛇形）
                                if (_mineDrop > 0)
                                {
                                    // 蛇形下移：挖脚下 1 格（扫描下一层）
                                    tX = (int)((myX + 8) / 16f);
                                    tY = (int)((myY + 40f) / 16f);   // ★ 脚底行（bot 高42px，myY+16 是身体中部=挖不到脚下→不下落，bug）
                                    _mineDrop--;
                                    _vx = 0f;   // 下移帧不水平走（物理重力拉落）
                                }
                                else
                                {
                                    // ★ 直挖 = 面前 3 格全高 force 挖掘（覆盖物理碰撞范围）。
                                    //   ⚠️ 旧实现只扫 bot 中心 ±1（3×3）+ 检测式（只挖 Map==2）：掉坑后坑壁在
                                    //   3×3 扫描范围外 → 队列恒空 → KillTile 一个不发 → 物理撞坑壁 → 卡死
                                    //   （实测 ProbeL 掉坑 y 4950→5054 后冻结，KillTile 计数=0）。
                                    //   现在 MineFace force 无条件入队面前 3 格全高 → 洞壁必然进队列 → 挖穿脱困。
                                    //   ★ 不再设 _minePause 停留：bot 是发包器，边走边挖，永不死锁。
                                    int cgx = (int)((myX + 8f) / 16f), cgy = (int)((myY + 21f) / 16f);  // bot 中心格
                                    tX = cgx; tY = cgy;   // 日志/兜底用
                                    _mineTarget++;
                                    MineFace(cgx, cgy, walkDir);
                                }
                                _mineRun++;
                                // 自动蛇形（可选）：挖满换向距离 → 反向+下移 1 格扫描下一层
                                if (_mineSnake)
                                {
                                    int limit = (_mineDir == 1) ? 40 : 60;
                                    if (_mineRun >= limit)
                                    {
                                        _mineDir = (_mineDir == 1) ? 2 : 1;
                                        _mineRun = 0; _mineDrop = 1;
                                        Console.WriteLine($"[{_name}] ⛏️ 蛇形换向 -> {( _mineDir == 1 ? "左" : "右")}直挖");
                                    }
                                }
                            }
                            else
                            {
                                // 左下斜挖(3)/右下斜挖(4)：阶梯 45° 斜下
                                // 水平帧：挖面前 2 格宽×2 高隧道，bot 前进
                                // 下移帧：挖脚下 1 格 → 物理下落 1 格（每 2 格水平 + 1 格下降 = 45° 斜坡）
                                if (_mineDrop > 0)
                                {
                                    // 下移帧：挖脚下 1 层（bot 落下 1 格形成坡；2 帧给 KillTile 生效+物理下落）
                                    tX = (int)((myX + 8) / 16f);
                                    tY = (int)((myY + 40f) / 16f);   // ★ 脚底行（原 myY+16=身体中部，挖不到脚下→bot 不下降=斜挖不斜下，实测右下斜挖 y 不动）
                                    _blastQueue.Clear();
                                    for (int dx = -1; dx <= 1; dx++)
                                        AddBlast(tX + dx, tY, true);
                                    _mineDrop--;
                                    _vx = 0f;
                                }
                                else
                                {
                                    // ★ 斜挖水平帧：面前 3 格全高 force（MineFace，覆盖物理碰撞范围，防洞壁在扫描外卡死）。
                                    //   下移帧（挖脚下）保持原样——斜挖靠"水平挖穿 + 挖脚下下落"形成 45° 阶梯。
                                    int cgx = (int)((myX + 8f) / 16f), cgy = (int)((myY + 21f) / 16f);  // bot 中心格
                                    tX = cgx; tY = cgy;
                                    _mineTarget++;
                                    MineFace(cgx, cgy, walkDir);
                                    // 每水平 2 格 → 下移 2 帧（约 45° 斜坡节奏）
                                    if (++_mineRun >= 2) { _mineRun = 0; _mineDrop = 2; }
                                    // ★ 发包器不设停留，持续推进
                                }
                            }

                            // ★ 范围破坏：兜底（MineFace 已填面前 3×3；此分支仅在极端情况下队列仍空时触发）
                            if (_mineDir != 0 && _blastQueue.Count == 0)
                            {
                                // ★ 兜底：再扫一遍站格面前 3×3（force 无条件入队——绝不让队列空）
                                int cgx2 = (int)((myX + 8f) / 16f), cgy2 = (int)((myY + 21f) / 16f);
                                MineFace(cgx2, cgy2, walkDir);
                                _minePause = 0;   // ★ 不设停留（force 模式队列恒非空，停留 = 永不推进）
                            }
                            selectedItem = _handSlot; // 保持手持工具
                            control = (byte)((_mineDir == 0 ? 4 : (walkDir < 0 ? 4 : 8)) | 32); // 挥动
                            Console.WriteLine($"[{_name}] ⛏️ {curTarget} ({(_mineDir != 0 ? (int)((myX + (walkDir < 0 ? -1 : 1)) / 16f) : (int)((myX + 8) / 16f))},{tY}) 槽{_handSlot}");
                            // ★ bot 只是发包器：挖帧后【不设停留】直接推进（边走边挖）。
                            //   原 _minePause=1 在队列持续非空时被反复重置 = 永不推进 = 假"卡死"
                            //   （用户点醒：没有卡死，只有漏发包/错误停留）。KillTile 每帧都发，
                            //   服务器异步挖掉面前墙，bot 物理持续推进，挖穿后自然前进。
                            // ★ 挖帧 tick 也跑本地物理（保持连续推进；非挖帧同样跑，if/else 互斥每 tick 一次）
                            bool stay = _mineDir == 0 || _minePause > 0 || _mineDrop > 0;
                            float _x0 = myX;
                            PhysicsStep(stay ? 0f : walkDir, stay ? 0f : 0.6f, false, false, ref myX, ref myY);
                            if (tick % 40 == 0 && _mineDir != 0)
                            {
                                int cgx = (int)((myX + walkDir * 16) / 16f), cgy = (int)((myY + 8f) / 16f);
                                // ★ 修复（全面审查 2026-08-15）：原日志直接访问 _map.Map[cgx, cgy±1] 无边界检查——
                                //   挖矿靠近地图边缘（cgx±1 或站格越界）或 _map.Map 未加载时抛 IndexOutOfRange/
                                //   NullReference 异常 → 主循环 try 兜底吞掉但该 tick 行为中断（周期性 2 秒一次）。
                                //   加 null + 边界防护后才读日志。
                                if (_map.Map != null && cgx - 1 >= 0 && cgy - 1 >= 0 && cgx + 1 < _map.Width
                                    && cgy + 1 < _map.Height && (int)(myX / 16f) >= 0 && (int)(myX / 16f) < _map.Width
                                    && (int)(myY / 16f) >= 0 && (int)(myY / 16f) < _map.Height)
                                    Console.WriteLine($"[{_name}] 🔍 物理推进: x {_x0:F0}→{myX:F0} walkDir={walkDir} stay={stay} 面前Map=[{_map.Map[cgx, cgy - 1]},{_map.Map[cgx, cgy]},{_map.Map[cgx, cgy + 1]}] 站格Map={_map.Map[(int)(myX / 16f), (int)(myY / 16f)]}");
                            }
                            FlushBlast(5);   // 每帧发 5 个 KillTile（force 后入队速率↑，n=5 平衡发送；Spam 数学验证安全）
                            TryPickupNearby(pid, myX, myY);   // 主动拾取（不再延长停留，否则每 tick 捡火把 → 横挖卡死）
                            // ★ 挖矿卡墙检测（用户实报 2026-08-13：bot 卡在墙里/卡方块滑下去）：
                            //   本地 Map 滞后/未知格不阻挡 → 本地物理被误导卡住，但服务器位置在动 →
                            //   每 3 秒检查：本地 3 秒位移 <4px 且与服务器差 >16px → 全量跟随服务器（摆脱卡墙）
                            if (_mineDir != 0 && tick % 60 == 0)
                            {
                                if ((_srvX > 0f || _srvY > 0f) && Math.Abs(myX - _mineStuckX) < 4f && Math.Abs(myX - _srvX) > 16f)
                                {
                                    myX = _srvX; myY = _srvY; _vx = 0f; _vy = 0f;
                                    Console.WriteLine($"[{_name}] 🧱 挖矿卡墙：本地被 Map 误导，跟随服务器位置 ({myX:F0},{myY:F0})");
                                }
                                _mineStuckX = myX;
                            }
                        }
                        else
                        {
                            // 非挖帧：保持手持工具动作
                            selectedItem = _handSlot;
                            control = (byte)((_mineDir == 0 ? 4 : (walkDir < 0 ? 4 : 8)) | 32);
                            if (_mineDir == 0)
                            {
                                // 下挖：本地物理（重力+落地检测），挖空脚下自然下落
                                // 位移=速度（服务器物理积分一致），不再瞬移
                                PhysicsStep(0f, 1f, false, true, ref myX, ref myY);  // controlDown → fallThrough 穿平台
                                CheckMineDepthDone(myY);  // 80 格转横向 / 停滞 10s 强制转
                                // 挖帧节奏：落地站稳后每 6 tick 挖一次（KillTile 3x3），挖空脚下自然下落
                            }
                            else if (_minePause > 0)
                            {
                                _minePause--;   // 挖后停留：等掉落物生成+自动拾取
                            }
                            else if (_mineDrop > 0)
                            {
                                // 下移帧不水平走（物理重力拉落）
                            }
                            // ★ 本地物理：横挖统一走 PhysicsStep（重力+水平碰撞+落地）
                            //   撞墙顶住（等挖帧挖掉继续走）、贴地不穿墙
                            float moveSpd = (_mineDir == 0 || _minePause > 0 || _mineDrop > 0) ? 0f : 1f;
                            PhysicsStep(_mineDir == 0 || _minePause > 0 || _mineDrop > 0 ? 0f : walkDir, moveSpd > 0f ? 0.6f : 0f, false, false, ref myX, ref myY);
                            FlushBlast(5);   // 每帧发 5 个 KillTile（范围破坏队列，force 后速率平衡）
                            TryPickupNearby(pid, myX, myY);   // 主动拾取（不再延长停留）
                        }
                        }   // ★ 闭合世界底守卫 else
                    }

                    if (!busy && _attack)
                    {
                        // ★ 攻击模式起始点记录（边沿检测）：进入攻击瞬间锁定当前位置，
                        //   追击跑出起始点 150 格 → 放弃（防追怪满图乱跑，用户实报）
                        if (_attackWasOn == false) { _attackWasOn = true; _attackHomeX = myX; _attackHomeY = myY; }
                        // ★ 攻击模式全程手持武器（含无目标待机）：切到攻击模式立即把手持切回槽0（武器）。
                        //   否则从挖矿模式切来会残留镐(_handSlot=8) → 待机/挥剑时手持镐 → "攻击不拿武器"（用户实报）
                        if (_handSlot != 0) _handSlot = 0;
                        // ★ 卡墙撤退：撞墙放弃目标后反向走开 30 tick(1.5s) 脱离卡点——
                        //   否则 bot 原地不动，冷却(7.5s)结束又锁回同一只怪 → "放弃→又锁→又撞墙"死循环刷屏
                        if (_retreatTick > 0)
                        {
                            _retreatTick--;
                            // ★ 撤退方向 = 朝起始点（原"walkDir 反向"可能退到更远处——walkDir 是追怪方向，
                            //   反向=背对怪，但怪在起始点方向时反退=远离；改为朝 _attackHome 撤退）
                            int backDir = _attackHomeX > myX ? 1 : -1;
                            control = (byte)(backDir > 0 ? 8 : 4);
                            PhysicsStep(backDir, 1f, false, false, ref myX, ref myY);
                            busy = true;
                            curMode = "attack";
                            curTarget = "🚧 撤退回防区";
                        }
                        else
                        {
                        // 1) 锁敌攻击：找最近的敌对 NPC（200 格内，主动追过去打）
                        // ★ 过滤非敌对：城镇 NPC/小动物/友军不该打（TShock 拦城镇 NPC + 打小动物没意义）
                        // ★ 索敌：每 tick 选最近敌对目标（还原原始逻辑——持久锁定会让 bot 死追远处的怪，
                        //   即使路径上经过更近的怪也不换 = "莫名其妙"；每 tick 重扫最近最符合直觉）
                        // ★ 回防区：放弃追怪后走回起始点才恢复索敌（防在远处原地索敌 → 又追远怪 → 无限循环）
                        int targetId = -1; float bestD = _attackRange * 16f;   // 声明在分支外（回防区/索敌/追击共用；★ 索敌范围可调）
                        float bestW = _attackRange * 16f;   // 加权距离（选目标用：直线距离 + 垂直差惩罚，bestD 保留真实距离）
                        if (_attackReturning)
                        {
                            float hx3 = _attackHomeX - myX;
                            int hdir = hx3 > 0 ? 1 : -1;
                            float bx2 = myX;
                            control = (byte)(hdir > 0 ? 8 : 4);
                            PhysicsStep(hdir, 1f, false, false, ref myX, ref myY);
                            // 走不动（坑壁/地形）→ 挖穿脱困（回防区挖墙，比卡死强）
                            if (Math.Abs(myX - bx2) < 1.5f)
                            {
                                int cgx2 = (int)((myX + 8f) / 16f), cgy2 = (int)((myY + 21f) / 16f);
                                if (!_map.IsLoaded(cgx2 + hdir, cgy2)) RequestSection(cgx2 + hdir, cgy2);
                                MineFace(cgx2, cgy2, hdir);
                                selectedItem = _handSlot;
                                FlushBlast(5);
                            }
                            busy = true;
                            curMode = "attack";
                            curTarget = "🏠 回防区";
                            if (Math.Abs(myX - _attackHomeX) < 60f) _attackReturning = false;   // 回到起点附近 → 恢复索敌
                        }
                        else
                        {
                        // ★ 放弃冷却：追怪失败后 5 秒不索敌（防 _npcs 每 6 秒重建 → 怪 id 变 → 冷却失效 → 反复重追同一只远怪）
                        if (_attackGiveUpTick > 0)
                        {
                            _attackGiveUpTick--;
                            // 冷却中：不索敌，站定等（怪会自己靠近）
                        }
                        else
                        {
                        foreach (var kv in _npcs)
                        {
                            if (!IsHostileNpc(kv.Value.Type)) continue;            // 城镇 NPC/小动物不打
                            if (Environment.TickCount - kv.Value.Ticks > 3000) continue; // ★ 幽灵怪（>3 秒未更新=已死/视野外残留）排除——防 bot 追过期坐标满图跑
                            if (kv.Key == _attackBlockId && _attackBlockTick > 0) continue; // 撞墙卡死过/冷却中不锁
                            float dx = kv.Value.X - myX, dy = kv.Value.Y - myY;
                            float d = (float)Math.Sqrt(dx * dx + dy * dy);
                            // ★ 索敌加权（审查 2026-08-13）：垂直差 >5 格 → 距离 ×1.6 降权——
                            //   墙后/深坑对面的怪直线近但绕路远，直线追必撞墙卡死；优先选同高度的怪
                            float w = d * (Math.Abs(dy) > 80f ? 1.6f : 1f);
                            if (w < bestW) { bestW = w; bestD = d; targetId = kv.Key; }
                        }
                        }
                        if (_attackBlockTick > 0) _attackBlockTick--;   // 卡死目标冷却倒计时
                        }   // ★ 回防区 else 闭合

                        if (targetId >= 0)
                        {
                            busy = true;
                            var tgt = _npcs[targetId];
                            curMode = "attack";
                            curTarget = $"NPC({tgt.X:F0},{tgt.Y:F0})#{tgt.Type}";
                            float dx = tgt.X - myX, dy = tgt.Y - myY;
                            int dir = dx > 0 ? 1 : -1;
                            walkDir = dir;

                            if (bestD < 6f * 16f)
                            {
                                // 够近 → 面向敌人攻击（★ 审查 2026-08-13：原 3.5 格过近——天顶剑射程 11 格+，
                                //   放宽到 6 格（96px）→ 更多怪在射程内直接打，减少无谓追击/乱跑）
                                // ★ releaseUseItem 机制：服务器攻击触发需 controlUseItem && releaseUseItem，
                                //   releaseUseItem=!controlUseItem 每帧取反 → 一直按住永远不触发！
                                //   必须模拟"按6帧+松2帧"周期（真实客户端按住=自动连击）
                                //   （手持已在攻击分支开头统一切回武器槽0）
                                control = (byte)(dir > 0 ? 8 : 4);
                                if (atkTicks % 8 < 6) control |= 32; // 挥剑 6 帧，松手 2 帧恢复 releaseUseItem
                                _vx = 0f;   // 原地攻击（服务器物理自行落地）
                                selectedItem = 0;
                                if (atkTicks % 8 == 0)
                                {
                                    SendNpcStrike(targetId);  // ★ type 28: 服务器用手持武器伤害打怪（近战伤害判定）
                                    Console.WriteLine($"[{_name}] ⚔️ 天顶剑攻击 pos=({myX:F0},{myY:F0}) 目标({tgt.X:F0},{tgt.Y:F0}) HP={tgt.Life}");
                                }
                            }
                            else
                            {
                                // 追击：朝敌人走，够近则停（★ 本地物理：撞墙顶住+目标高自动跳，不穿墙）
                                // ★ 追太久/跑太远放弃（用户实报 2026-08-13：开启打怪后 bot 追怪满图乱跑，
                                //   实测 Bot_1/2/3 追到出生点 487 格外）：同一目标连续追 >10 秒(200tick)
                                //   或当前距离 >200 格 → 放弃（冷却 7.5s 不再锁），防怪一路跑 bot 一路追。
                                //   ⚠️ _npcs 每 6 秒清空重建 → 怪 id 全变 → targetId 计时被重置（永远到不了 200），
                                //   所以【位置限制】是主力：跑出起始点 150 格 → 放弃回撤（_attackHome 边沿记录）。
                                float hx2 = myX - _attackHomeX, hy2 = myY - _attackHomeY;
                                if (_attackTargetId != targetId) { _attackTargetId = targetId; _attackChaseTick = 0; }
                                _attackChaseTick++;
                                if (_attackChaseTick > 200 || bestD > 200f * 16f || hx2 * hx2 + hy2 * hy2 > (150f * 16f) * (150f * 16f))
                                {
                                    _attackStall = 0; _attackChaseTick = 0;
                                    _attackBlockId = targetId; _attackBlockTick = 150;
                                    _attackGiveUpTick = 100; _attackReturning = true;   // ★ 全局放弃冷却 + 回防区（走回起点再打）
                                    _retreatTick = 60;         // 撤退 3 秒（朝起始点方向）
                                    Console.WriteLine($"[{_name}] 🏳️ 追击过远（距起始点 {Math.Sqrt(hx2*hx2+hy2*hy2)/16f:F0} 格），放弃回撤");
                                }
                                else
                                {
                                // ★ 卡死检测：追击连续 90 tick(4.5s) 位移 <1px → 撞墙顶死了 → 放弃该目标（冷却 150 tick 不再锁），
                                //   防"锁定 65 格外目标 → 直线追 → 撞墙卡死在原地"（5 bot 全卡同点就是这么来的）
                                float px = myX, py = myY;
                                control = (byte)(dir > 0 ? 8 : 4);
                                bool wantJump = dy < -2f * 16f;   // 目标比自己高 2 格 → 跳
                                PhysicsStep(dir, 1f, wantJump, false, ref myX, ref myY);
                                if (Math.Abs(myX - px) < 1f && Math.Abs(myY - py) < 1f)
                                {
                                    if (++_attackStall >= 90)
                                    {
                                        _attackStall = 0;
                                        _attackBlockId = targetId; _attackBlockTick = 150;   // 冷却期不再锁它
                                        _attackGiveUpTick = 100; _attackReturning = true;              // ★ 全局放弃冷却 + 回防区
                                        _retreatTick = 60;                                   // 撤退 3 秒（朝起始点）
                                        Console.WriteLine($"[{_name}] 🚫 追击停滞（撞墙），放弃目标 #{targetId}，撤退回防区");
                                    }
                                }
                                else _attackStall = 0;
                                }
                            }
                            atkTicks++;
                            if (TryPickupNearby(pid, myX, myY)) {} // 攻击打死怪后拾取掉落（钱币/凝胶等）
                        }
                        else
                        {
                            // ★ 无目标原地待机（attack 模式）：不巡逻、不捡东西、不追地上的火把
                            //   之前 vx/walkDir 残留 → bot 无怪时乱跑（"一直向左跑"）
                            //   物理仍跑（重力保持贴地），无水平输入
                            PhysicsStep(0f, 1f, false, false, ref myX, ref myY);
                            control = (byte)(walkDir < 0 ? 4 : 8); // 保持面向
                            if (tick % 200 == 0) Console.WriteLine($"[{_name}] 无目标，原地待机 pos=({myX:F0},{myY:F0})");
                        }
                        }   // ★ 卡墙撤退 else 闭合
                    }

                    if (!busy && !_attack && !_mine && _walk && _cmdMoveLeft <= 0)
                    {
                        // ★ 修复（状态一致性审查 2026-08-15）：入口补 `!_mine && _walk`——
                        //   原条件只查 `!_attack`："停止"命令设 _walk=false 后 bot 仍进入此分支
                        //   继续拾取/散步（附近有掉落物就走去捡 = "停止不彻底"）；挖矿命令设
                        //   _mine=true 但挖矿分支因 busy 未执行时也可能落到此处。现在 _walk=false
                        //   （停止）→ 完全站定；_mine=true → 等挖矿分支处理。
                        // ★ 拾取失败全局冷却（审查修复）：捡不动（服务器拒绝/追不到）→ 5 秒不捡专心散步。
                        //   根因：出生点堆积 ~35 个测试遗留掉落物，bot 逐个尝试（每个 10s 超时）→ 长期
                        //   pickup 卡死（实测 Bot_0/1/2 固定 12+ 秒不动）。冷却期跳过拾取 → 散步为主。
                        if (_pickupCooldown > 0)
                        {
                            _pickupCooldown--;
                        }
                        else
                        {
                        // 2) 自动拾取：找最近的地上物品（10 格内），走过去；靠近后主动发 type 21 拾取包
                        //    （Terraria 服务器不自动拾取——客户端必须发拾取包声明，否则物品永远在地上）
                        // ★ attack 模式不捡物品：无怪时 bot 会追着地上的火把/掉落物到处跑（"一直向左跑"），
                        //   攻击模式应专注打怪（原地等怪刷新），拾取交给挖矿模式
                        // ★ _cmdMoveLeft>0（定向移动）也不捡：先走到位再干活（用户实报"拿着刀乱跑捡东西"）
                        int itemId = -1; float bestI = 10f * 16f;
                        foreach (var kv in _items)
                        {
                            float dx = kv.Value.X - myX, dy = kv.Value.Y - myY;
                            float d = (float)Math.Sqrt(dx * dx + dy * dy);
                            if (d < bestI) { bestI = d; itemId = kv.Key; }
                        }
                        if (itemId >= 0)
                        {
                            // ★ 拾取失败黑名单：同物品失败≥3 次（服务器拒绝：reservedFor 他人/背包满）
                            //   → 丢弃本地追踪继续散步，不再尝试（防抽搐刷屏）
                            if (_pickupIgnore.Contains(itemId))
                            {
                                // ★ 黑名单物品 → 清空全部物品追踪立即恢复散步：
                                //   单纯 Remove(itemId) 无意义：服务器 case 21 下帧又广播回来
                                //   → _items 又填充 → 下 tick 又被选中 → 黑名单再次 Remove → 死循环
                                //   → 主循环永远被拾取分支占据 = pickup mode 恒定（实测 6 分钟不动）。
                                //   Clear() 后 bot 立即恢复散步，新掉落物 case 21 重新加入自然拾取。
                                _items.Clear();
                                _pickupCooldown = 100;   // ★ 黑名单 → 5 秒全局冷却（专心散步，防逐个物品长期卡拾取）
                            }
                            else
                            {
                                // ★ 拾取超时放弃（审查修复）：同一物品 10 秒没到手 → 黑名单放弃。
                                //   根因：bot 移动慢 → 追掉落物走不到"够近" → 永远停在"走过去"分支 →
                                //   黑名单（只在够近失败计数）永不触发 → pickup mode 恒定为卡死
                                //   （实测 5 bot 全卡 (33708,5062) 静止）。超时放弃 → 恢复散步。
                                if (itemId != _pickupItemId) { _pickupItemId = itemId; _pickupStartTick = tick; }
                                else if (tick - _pickupStartTick > 200)
                                {
                                    _pickupIgnore.Add(itemId);
                                    _items.Clear();
                                    _pickupItemId = -1;
                                    _pickupCooldown = 100;   // ★ 超时放弃 → 5 秒冷却
                                    // 不设 busy → 落回散步分支
                                }
                                else
                                {
                                busy = true;
                                curMode = "pickup";
                                curTarget = $"item#{itemId}";
                                var it = _items[itemId];
                                float idx2 = it.X - myX;
                                int dir = idx2 > 0 ? 1 : -1;
                                walkDir = dir;
                                control = (byte)(dir > 0 ? 8 : 4);
                                if (bestI > 2.5f * 16f)
                                {
                                    PhysicsStep(dir, 1f, false, false, ref myX, ref myY); // 走过去（本地物理）
                                }
                                else
                                {
                                    // 够近：主动发拾取包（type 21 完整物品数据）→ 服务器验证后进背包
                                    SendPickup(itemId, it);
                                    // ★ 补发 type 151（物品消失）：TryPickupNearby 有、此分支漏了 →
                                    //   物品不消失 → 服务器下帧又广播 → 无限重试（抽搐）；补上后服务器正常移除
                                    SendItemTurnToAir(itemId);
                                    _items.Remove(itemId);
                                    Console.WriteLine($"[{_name}] 🧺 拾取物品#{itemId} {ItemName(it.Type)} pos=({it.X:F0},{it.Y:F0})");
                                    // ★ 防抽搐计数：发送后若物品下帧仍在（拾取失败）→ 再被选中累计；≥3 次进黑名单
                                    _pickupTries[itemId] = _pickupTries.TryGetValue(itemId, out var pt) ? pt + 1 : 1;
                                    if (_pickupTries[itemId] >= 3) { _pickupIgnore.Add(itemId); _pickupTries.Remove(itemId); _pickupCooldown = 100; }   // 失败 3 次 → 黑名单 + 5 秒冷却
                                    _pickupItemId = -1;
                                }   // 够近 else 闭
                                }   // busy else（I）闭
                            }       // 黑名单 else（H）闭
                        }           // itemId>=0（E）闭
                    }               // 拾取冷却 else（D）闭
                    }               // if (!busy && !_attack...)（A）闭

                    if (!busy)
                    {
                        // ★ 非挖矿/攻击模式：手持切回武器槽0——防"从挖矿切来残留镐/斧，
                        //   散步/拾取/待机时手里还拿着工具乱跑"（用户实报"手里拿着奇怪的东西"）
                        if (_handSlot != 0)
                        {
                            _handSlot = 0;
                            SendItemSlot(pid, (short)0, (short)_inventory[0]);
                        }
                        // ★ 定向移动命令（向左走/向右走 N 秒）：优先于随机散步——
                        //   用于走到清好的路/指定位置再干活（用户要求"先移动再挖"）
                        if (_cmdMoveLeft > 0)
                        {
                            _cmdMoveLeft--;
                            curMode = "walk";
                            walkDir = _cmdMoveDir;
                            control = (byte)(walkDir < 0 ? 4 : 8);
                            PhysicsStep(walkDir, 1f, false, false, ref myX, ref myY);
                        }
                        else
                        {
                        // 3) 随机散步（原逻辑）
                        curMode = "walk";
                        if (walkTicksLeft <= 0)
                        {
                            int r = MainRand.Next(10);
                            if (r < 4 || !_walk) { walkDir = 0; walkTicksLeft = _walk ? MainRand.Next(2, 5) : 999999; }
                            else { walkDir = MainRand.Next(2) == 0 ? -1 : 1; walkTicksLeft = MainRand.Next(3, 10); }
                        }
                        walkTicksLeft--;

                        if (walkDir != 0)
                        {
                            control = (byte)(walkDir < 0 ? 4 : 8);
                            float bx = myX;
                            PhysicsStep(walkDir, 1f, false, false, ref myX, ref myY); // 散步（本地物理）
                            // ★ 散步卡墙/悬空跟随（防抽搐，用户实报 2026-08-13）：本地 Map 滞后/未知区不阻挡
                            //   → 本地物理与服务器偏差 → 抽搐/卡空。每 3 秒：本地 3 秒位移 <4px 且与服务器差
                            //   >16px → 全量跟随服务器位置（摆脱本地 Map 误导）。
                            if (tick % 60 == 0)
                            {
                                if ((_srvX > 0f || _srvY > 0f) && Math.Abs(myX - _mineStuckX) < 4f && Math.Abs(myX - _srvX) > 16f)
                                {
                                    myX = _srvX; myY = _srvY; _vx = 0f; _vy = 0f;
                                    Console.WriteLine($"[{_name}] 🧱 散步卡墙/悬空：跟随服务器位置 ({myX:F0},{myY:F0})");
                                }
                                _mineStuckX = myX;
                            }
                            // ★ 散步破坏模式（用户要求 2026-08-13）：默认【不破坏】纯走（撞墙换向，地形保持）；
                            //   "散步破坏"命令开 → 撞墙挖穿阻挡方块继续走（复用 MineFace 面前列破坏）。
                            if (Math.Abs(myX - bx) < 1.5f)   // 走不动（撞墙/卡坑）
                            {
                                if (_walkBreak)
                                {
                                    int cgx = (int)((myX + 8f) / 16f), cgy = (int)((myY + 21f) / 16f);
                                    int fxC = cgx + walkDir;
                                    if (!_map.IsLoaded(fxC, cgy)) RequestSection(fxC, cgy);
                                    MineFace(cgx, cgy, walkDir);
                                    selectedItem = _handSlot;
                                    FlushBlast(5);
                                }
                                else walkTicksLeft = 0;   // 不破坏 → 随机换向
                            }
                        }
                        else if (!_walk) curMode = "idle"; // 全关 → 待命
                        }
                    }

                    if (jumpCooldown > 0) jumpCooldown--;

                    // mode 修正：有激活主模式时（挖矿/打怪/跟随/拾取），散步只是找目标动作，不覆盖主模式
                    if (curMode == "walk" || curMode == "idle")
                    {
                        if (_mine) { curMode = "mine"; curTarget = "掘进中"; }
                        else if (_attack) { curMode = "attack"; curTarget = "搜寻目标"; }
                        else if (_followName != null) { curMode = "follow"; curTarget = _followName; }
                    }

                    // 模式写入共享状态（STATE 上报）
                    lock (_stateLock) { _mode = curMode; _targetText = curTarget; }

                    // ★ 移动路径区块预加载：前方/脚下未知格 → 请求区块（防走进未知区域物理失灵）
                    PrefetchSections(myX, myY, walkDir);

                    // 每 40 tick (2秒) 输出结构化状态（面板监控用）
                    if (tick % 40 == 0)
                        EmitState(myX, myY);

                    // ★ 应用瞬移目标（世界底守卫/传送命令共用）：发包前覆盖本地坐标，
                    //   服务器 case13 无条件接受 position → 瞬移生效（SendTeleport(65) 被 TShock 拦）
                    if (_tpTarget.HasValue)
                    {
                        myX = _tpTarget.Value.X; myY = _tpTarget.Value.Y;
                        _vx = 0f; _vy = 0f; _jumpHeld = false;
                        Console.WriteLine($"[{_name}] ✈️ 瞬移生效 → ({myX:F0},{myY:F0})");
                        _tpTarget = null;
                    }

                    // ── 发送 PlayerUpdate ──
                    // Info1 bit2=HasVelocity：只有有速度时才带 velocity（服务器校验位置/速度一致性）。
                    // 静止不带 → 服务器物理自己管重力（下挖挖空脚下后自然下落，不受 vy=0 抵消）
                    // ★ 服务器物理照抄：velocity 发本地 3 子步进结果（服务器以其为积分起点重算 3 帧，
                    //   本地/服务器同算法同输入 → 位置零漂移）；controlJump 位（16）必须发（原代码从未发过，
                    //   服务器侧跳跃从不生效——悬空感知根因之一）
                    if (_jumpHeld) control |= 16;   // controlJump 位（本 tick 3 子步与服务器同步按住）
                    // ★ 挖矿模式【不上报 velocity】（02:42 W3 垂直下潜实测通过的配置）：
                    //   bot 本地物理速度与服务器积分不一致（本地 Map 不完整）→ TShock 位置校验
                    //   拒绝 → 服务器位置与 bot 本地漂移 → KillTile 目标格超 MaxRangeForDisabled=10
                    //   被拒 → 挖不动。只上报位置（服务器 case13 无条件接受 position=vector5）。
                    bool withVel = (_vx != 0f || _vy != 0f) && !_mine;
                    using var ms = new MemoryStream();
                    using var bw = new BinaryWriter(ms, Encoding.UTF8, true);
                    bw.Write(pid);       // Player ID
                    bw.Write(control);   // Control: 方向键 + 跳 + 攻击
                    bw.Write((byte)(withVel ? 4 : 0));   // Info1: bit2 = 含 velocity
                    bw.Write((byte)0);   // Info2
                    bw.Write((byte)0x40); // Info3: bit6 = lastItemUseAttemptSuccess（攻击必需！
                                          // 服务器 ItemCheck: 远程玩家 flag2 &= lastItemUseAttemptSuccess，
                                          // 为 false 则永远无法开始使用物品 → 攻击无效）
                    bw.Write((byte)selectedItem); // Selected Item（攻击=0武器，喝药=药水槽）
                    bw.Write(myX);       // 位置（已随服务器广播修正）
                    bw.Write(myY);
                    if (withVel)
                    {
                        bw.Write(_vx);       // Velocity X（服务器按此校验/驱动水平移动）
                        bw.Write(_vy);       // Velocity Y（下落时=重力速度）
                    }
                    Proto.SendPacket(_bw, 13, ms.ToArray());

                    // 每 5 tick (1秒) 发一条聊天
                    if (_chatInterval > 0 && tick % _chatInterval == 0 && _chatMsgs.Length > 0)
                    {
                        string msg = _chatMsgs[MainRand.Next(_chatMsgs.Length)];
                        SendChat(msg);
                        Console.WriteLine($"[{_name}] 聊天: {msg}");
                    }

                    if (tick % 100 == 0) Console.WriteLine($"[{_name}] 存活 {tick / 20} 秒 pos=({myX:F0},{myY:F0}) dir={walkDir} items={_items.Count} npcs={_npcs.Count}");
                    Thread.Sleep(50);   // 20 tick/s（提速：原 5 tick/s 移动太慢）
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Bot] 存活模式异常: {ex.Message}");
                    return;
                }
            }
        }

        // 传送：Teleport(65) 客户端→服务器 —— 传自己到指定坐标（num2=0 普通坐标传送）
        // 格式: flags(byte, bits0/1 决定类型) + playerId(Int16) + X + Y + style(byte) [+ extraInfo]
        // ★ 纯客户端方案：不需要服务器插件。TShock 会校验 tshock.rod 权限（无权限被拦并拉回）——
        //   若被拦需在 TShock 给账号/组加 tshock.rod（仅服务器侧权限配置，非插件）
        void SendTeleport(float tx, float ty)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, true);
            bw.Write((byte)0x00);      // flags: num2=0（普通坐标传送，自己）
            bw.Write((short)_myPid);   // 自己 PlayerId
            bw.Write(tx);
            bw.Write(ty);
            bw.Write((byte)0);         // style 0（普通传送，落点=底部）
            Proto.SendPacket(_bw, 65, ms.ToArray());
        }

        // 网络文本转字符串（带 TShock 前缀截断兜底）
        static string ReadNetworkText(byte[] payload)
        {
            using var br = new BinaryReader(new MemoryStream(payload));
            try
            {
                byte mode = br.ReadByte();
                switch (mode)
                {
                    case 0: return Proto.ReadString(br); // Literal
                    case 1: // Formattable: text + args
                        string t1 = Proto.ReadString(br);
                        int n1 = br.ReadInt32();
                        for (int i = 0; i < n1 && i < 8; i++) Proto.ReadString(br);
                        return t1;
                    case 2: return "[" + Proto.ReadString(br) + "]"; // Localized key
                    case 3:
                        string t3 = Proto.ReadString(br);
                        int n3 = br.ReadInt32();
                        for (int i = 0; i < n3 && i < 8; i++) Proto.ReadString(br);
                        return "[" + t3 + "]";
                    default: return $"mode={mode}";
                }
            }
            catch { return $"<解析失败 len={payload.Length}>"; }
        }

        // 容错解析聊天 NetworkText（从 BinaryReader 读）：mode 0=Literal 直接取文本
        static string ReadNetworkTextLenient(BinaryReader br)
        {
            try
            {
                byte mode = br.ReadByte();
                if (mode == 0) return Proto.ReadString(br);      // Literal: 纯文本（聊天最常见）
                if (mode == 2) return "[" + Proto.ReadString(br) + "]"; // Localized
                // mode 1/3: Formattable —— 文本 + 参数数量 + 参数
                string t = Proto.ReadString(br);
                int n = br.ReadInt32();
                for (int i = 0; i < n && i < 8; i++) Proto.ReadString(br);
                return t;
            }
            catch { return ""; }
        }

        // 聊天命令控制：玩家在游戏里发 "Bot名 命令"
        // 只响应以自己名字开头的消息（防系统消息/闲聊/确认回复误触发）
        void CheckCommand(string chat, string authorName = null)
        {
            if (string.IsNullOrEmpty(chat)) return;
            string c = chat.Trim();
            if (!c.StartsWith(_name)) return; // 非本 bot 的命令消息，忽略
            string rest = c.Substring(_name.Length).TrimStart(':', '：', ' ', '\t');
            if (rest.Length == 0) return;
            ReceiveCommand(rest, authorName);
        }

        // ★ 挖矿/砍树自动选工具：
        //   wantAxe=true → 找斧（10铁斧/3506铜斧），否则找镐（1铁镐/3509铜镐）
        //   ★ 服务器真实槽位(_serverSlots)优先：SSC 角色初始槽1=铜镐/槽2=铜斧（tsCharacter 实查），
        //     游客初始背包同样槽1=铜镐。声明值(_inventory)仅兜底——SSC 下 bot 声明槽8=铁镐可能
        //     不被服务器接受（tsCharacter 槽8 仍空）→ 手持槽8=空 → KillTile 被拒 → "挖不动"（实测 DirT2）。
        //     ★ 上一轮改成 _inventory 优先导致此 bug（当时为修"拿刀"，真正该修的是别覆盖槽1/2，见 SendInventory）
        int FindToolSlot(bool wantAxe)
        {
            // 镐/斧物品 ID（官方 ItemID：1=IronPickaxe 10=IronAxe 3509=CopperPickaxe 3506=CopperAxe）
            // ★ SSC 初始角色工具是 Internal Item ID【负数】：-13=铜镐 -16=铜斧（tsCharacter 实查 H2 槽1=-13 槽2=-16）
            int[] axeIds = { 10, 3506, -16 };   // 铁斧 / 铜斧 / 铜斧(负数)
            int[] pickIds = { 1, 3509, -13 };   // 铁镐 / 铜镐 / 铜镐(负数)

            // 1) ★ 服务器真实槽位优先（SSC 角色 / 游客初始背包，手持此槽服务器一定认）
            //   先找铁镐/铁斧（强工具，深层/地狱可挖），再铜镐/铜斧（初始弱工具，深层挖不动卡死）
            foreach (var kv in _serverSlots)
            {
                if (kv.Key < 0 || kv.Key > 9 || kv.Value <= 0) continue;
                if (wantAxe ? kv.Value == 10 : kv.Value == 1) return kv.Key;   // 铁镐(1)/铁斧(10) 优先
            }
            foreach (var kv in _serverSlots)
            {
                if (kv.Key < 0 || kv.Key > 9 || kv.Value <= 0) continue;
                if (wantAxe ? axeIds.Contains(kv.Value) : pickIds.Contains(kv.Value)) return kv.Key;
            }
            // 2) 声明值兜底
            for (int i = 0; i < 10; i++)
            {
                int id = _inventory[i];
                if (id > 0 && (wantAxe ? axeIds.Contains(id) : pickIds.Contains(id))) return i;
            }
            // 3) 初始工具兜底：游客初始背包 槽1=铜镐 槽2=铜斧（Terraria 初始物品布局）
            return wantAxe ? 2 : 1;
        }

        // 敌对判定：排除城镇 NPC（不该打，TShock 会拦 + 打小动物无意义）
        // 城镇 NPC（Terraria 1.4.5 精确 ID）：Merchant 17, Nurse 18, ArmsDealer 19, Dryad 20, Guide 22,
        // OldMan 37, Demolitionist 38, Clothier 54, GoblinTinkerer 107, Mechanic 124, Santa 142, Wizard 147,
        // Truffle 160, Steampunker 178, DyeTrader 207, PartyGirl 208, Cyborg 209, TaxCollector 210,
        // Painter 227, WitchDoctor 228, Pirate 229, TravelingMerchant 368, Angler 369, SkeletonMerchant 453,
        // Tavernkeep 550, Golfer 588, Zoologist 589, TownCat 625, TownDog 626, TownBunny 627, Princess 653
        static readonly HashSet<int> TownNpcs = new()
        {
            17,18,19,20,22,37,38,54,107,124,142,147,160,178,207,208,209,210,227,228,229,
            368,369,453,550,588,589,625,626,627,653
        };
        // 小动物（图鉴 Critter）：不该打（打小动物没意义，还会被小动物拖着跑）。
        // ★ 表来自 decompiled-src NPCID.cs L4270 CountsAsCritter（官方图鉴小动物全集，1.4.5 权威）
        static readonly HashSet<int> CritterNpcs = new()
        {
            46, 303, 337, 540, 443, 74, 297, 298, 442, 611, 689, 377, 446, 612, 613,
            356, 444, 595, 596, 597, 598, 599, 600, 601, 604, 605, 357, 448, 374, 484,
            355, 358, 606, 359, 360, 485, 486, 487, 148, 149, 55, 230, 592, 593, 299,
            538, 539, 300, 447, 361, 445, 362, 363, 364, 365, 367, 366, 583, 584, 585,
            602, 603, 607, 608, 609, 610, 616, 617, 615, 639, 640, 641, 642, 643, 644,
            645, 646, 647, 648, 649, 650, 651, 652, 653, 654, 655, 661, 669, 671, 672,
            673, 674, 675, 677, 687, 688
        };
        bool IsHostileNpc(int type)
        {
            if (type <= 0) return false;              // 未知/无效
            if (TownNpcs.Contains(type)) return false;  // 城镇 NPC 不打
            if (CritterNpcs.Contains(type)) return false; // ★ 小动物不打（否则会锁定 65 格外的兔子当目标追 → 穿地形卡死）
            return true;                              // 其余敌对怪
        }

        // 判断 tile 是否实心阻挡（Map: 0=未知 1=空气/非阻挡 2=实心）
        // ★ 语义：0=未知按"可走"处理（若当实心，目标在未探索区时 A* 必失败 → 更糟地触发搭桥穿图），
        //   靠物理碰撞兜底 + PathFinder 对未知格加成本惩罚(14) 降低穿墙概率
        bool IsSolid(int tx, int ty)
        {
            if (tx < 0 || ty < 0 || tx >= _map.Width || ty >= _map.Height) return false;
            return _map.Map[tx, ty] == 2;
        }

        // ★ 玩家盒覆盖区域是否有未知格（Map==0）——本地物理在未知格区域"不阻挡"（官方 null 语义），
        //   与服务器（完整地图）必然不一致 → 悬空/空中行走/抽搐的根因。未知区域必须依赖服务器权威位置。
        bool IsLocalUnknown(float x, float y)
        {
            int tx0 = (int)(x / 16f), tx1 = (int)((x + 20f) / 16f);
            int ty0 = (int)(y / 16f), ty1 = (int)((y + 42f) / 16f);
            for (int ty = ty0; ty <= ty1; ty++)
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    if (tx < 0 || ty < 0 || tx >= _map.Width || ty >= _map.Height) return true;
                    if (_map.Map[tx, ty] == 0) return true;
                }
            return false;
        }

        // ★ 移动路径区块预加载：每 10 tick 检查移动方向前方 2 格 + 脚下 1 格是否有未知格（Map==0），
        //   有则请求该区块（服务器广播 TileSection → 本地 Map 修正）。否则 bot 走进未知区域物理失灵
        //   （悬空/空中行走/跳不上台阶全由此引发——服务器物理照抄的前提是完整地图，bot 只能主动补）
        int _prefetchTick = 0;
        void PrefetchSections(float x, float y, int dir)
        {
            if (_prefetchTick-- > 0) return;
            _prefetchTick = 10;
            int px = (int)((x + 8f) / 16f), py = (int)((y + 21f) / 16f);
            int[][] probes = {
                new[]{ px + dir, py }, new[]{ px + dir * 2, py }, new[]{ px + dir, py + 1 },
                new[]{ px, py + 2 }, new[]{ px + dir, py - 1 }
            };
            foreach (var p in probes)
            {
                int tx = p[0], ty = p[1];
                if (tx < 0 || ty < 0 || tx >= _map.Width || ty >= _map.Height) continue;
                if (_map.Map[tx, ty] == 0) { SendSectionRequest(tx, ty); return; }  // 每 tick 最多请求 1 个区块
            }
        }

        // ═══════════ 服务器物理移植（decompiled-src/OTAPI/Terraria/Collision.cs + Player.cs 1:1 照抄）═══════════
        // 目标：本地物理与服务器 60Hz 物理逐帧一致 → 位置/速度/落地判定完全对齐 → 根治悬空/抽搐/空中行走
        // 关键事实（反编译确证）：
        //   - 服务器对每玩家无条件 Player.Update(i)，无 netMode 分支（Main.cs L22189-22206）
        //   - 重力 velocity.Y += 0.4f（60Hz），maxFallSpeed=10f，maxRunSpeed=3f，
        //     runAcceleration=0.08f，runSlowdown=0.2f（Player.cs L2313-2327）
        //   - jumpSpeed=5.01f，jumpHeight=15：按住期间每帧重设 vy=-5.01 并 jump--（升力帧，Player.cs L16767）
        //   - 落地 = Collision.TileCollision 把 velocity.Y 修正为贴地位移 → vy==0（Collision.cs L1859-1984）
        //   - bot 20Hz tick 内跑 3 子步进 = 服务器 3 帧；速度跨 tick 持久（服务器在包间继续积分，
        //     MessageBuffer case 13 无条件覆盖 position/velocity 为包内值）
        // 玩家盒 20×42（position=左上角），脚底 = y+42

        // tile 形态读取（替代 Main.tile[i,j]）：
        //   exists = Map!=0（0=未知=官方 null tile，不参与碰撞）；solid = Map==2（Solid && !SolidTop）
        //   solidTop = CollFlags bit3（SolidTop[type] && frameY==0，官方 L1888）；slope 1-4（CollFlags 码 2-5 减 1）；halfBrick
        (bool exists, bool solid, bool solidTop, int slope, bool halfBrick) GetTileShape(int tx, int ty)
        {
            if (tx < 0 || ty < 0 || tx >= _map.Width || ty >= _map.Height)
                return (false, false, false, 0, false);
            byte code = _map.GetSlopeCode(tx, ty);
            // ★ 未知格（Map==0）按【可走】处理——git HEAD（能挖矿的验证版本）的语义：
            //   IsSolid = Map==2（只有已确认实心才阻挡）。未知格=官方 null tile 不参与碰撞。
            //   bot 是发包器：未知区照样发 KillTile（服务器判断挖不挖）+ 物理可走，
            //   走进未知区后 PrefetchSections 请求区块 → 本地 Map 修正。绝不会"卡死"。
            if (_map.Map[tx, ty] == 0)
                return (false, false, false, 0, false);
            return (_map.Map[tx, ty] != 0, _map.Map[tx, ty] == 2, _map.IsSolidTop(tx, ty),
                    code >= 2 ? code - 1 : 0, code == 1);
        }
        int SlopeAt(int tx, int ty)
        {
            if (tx < 0 || ty < 0 || tx >= _map.Width || ty >= _map.Height) return 0;
            byte code = _map.GetSlopeCode(tx, ty);
            return code >= 2 ? code - 1 : 0;
        }
        bool HalfBrickAt(int tx, int ty)
        {
            if (tx < 0 || ty < 0 || tx >= _map.Width || ty >= _map.Height) return false;
            return _map.GetSlopeCode(tx, ty) == 1;
        }
        static bool AabbIntersect(float ax, float ay, float aw, float ah, float bx, float by, float bw, float bh)
            => ax + aw > bx && ax < bx + bw && ay + ah > by && ay < by + bh;

        // ═══ TileCollision（Collision.cs L1859-1984 1:1）═══
        // 输入输出 vx/vy：输入=速度，输出=修正后的位移（官方 position += result, velocity = result）
        void TileCollision(ref float x, ref float y, ref float vx, ref float vy,
                           int width, int height, bool fallThrough, bool fall2,
                           ref bool collDown, ref bool collUp)
        {
            collUp = false; collDown = false;
            float rx = vx, ry = vy;           // result
            float tvx = vx, tvy = vy;         // vector（原速度备份）
            float tx2 = x + vx, ty2 = y + vy; // vector2 目标盒
            float px = x, py = y;             // vector3 当前盒
            int v1 = (int)(x / 16f) - 1;
            int v2 = (int)((x + width) / 16f) + 2;
            int v3 = (int)(y / 16f) - 1;
            int v4 = (int)((y + height) / 16f) + 2;
            if (v1 < 0) v1 = 0; if (v2 > _map.Width - 1) v2 = _map.Width - 1;
            if (v3 < 0) v3 = 0; if (v4 > _map.Height - 1) v4 = _map.Height - 1;
            float num6 = (v4 + 3) * 16;   // 最高落地候选（官方 L1933/1941）
            int num = -1, num2 = -1, num3 = -1, num4 = -1;
            for (int i = v1; i < v2; i++)
            {
                for (int j = v3; j < v4; j++)
                {
                    var t = GetTileShape(i, j);
                    if (!t.exists) continue;                     // 官方 tile==null → skip
                    bool solid = t.solid || t.solidTop;          // 官方 flag = tileSolid || (solidTop && frameY==0)
                    if (!solid) continue;
                    float tileX = i * 16f, tileY = j * 16f;
                    int tileH = 16;
                    if (t.halfBrick) { tileY += 8f; tileH -= 8; } // 官方 L1903-1906 半砖抬高 8px
                    if (!(tx2 + width > tileX) || !(tx2 < tileX + 16f) ||
                        !(ty2 + height > tileY) || !(ty2 < tileY + tileH)) continue;
                    bool flag2 = false, flag3 = false;            // 斜坡跳过（官方 L1912-1927）
                    if (t.slope > 2)
                    {
                        if (t.slope == 3 && py + Math.Abs(vx) >= tileY && px >= tileX) flag3 = true;
                        if (t.slope == 4 && py + Math.Abs(vx) >= tileY && px + width <= tileX + 16f) flag3 = true;
                    }
                    else if (t.slope > 0)
                    {
                        flag2 = true;
                        if (t.slope == 1 && py + height - Math.Abs(vx) <= tileY + tileH && px >= tileX) flag3 = true;
                        if (t.slope == 2 && py + height - Math.Abs(vx) <= tileY + tileH && px + width <= tileX + 16f) flag3 = true;
                    }
                    if (flag3) continue;
                    if (py + height <= tileY)                     // 脚在上 → 落地候选（L1931）
                    {
                        collDown = true;
                        if ((!(t.solidTop && fallThrough) || !(vy <= 1f || fall2)) && num6 > tileY)
                        {
                            num3 = i; num4 = j;
                            if (tileH < 16) num4++;
                            if (num3 != num && !flag2)
                            {
                                // ★ 服务器权威覆盖（防"停在空中"）：本地 Map 可能滞后于服务器（挖掉的格
                                //   广播没同步，本地仍标实心）→ TileCollision 会把 bot 吸回"本地以为的地面"，
                                //   而服务器认为悬空持续拉下 → 抬回 vs 拉下反复 = 停在空中/上下振荡。
                                //   若服务器广播 y 比本地落地位置低 >8px（服务器认为 bot 更低/悬空）→
                                //   跳过落地吸附，让 bot 继续下落，直到服务器确认落地（_srvY≈落地位置）
                                float landY = tileY - height;   // 吸附后的 y
                                if (!(_srvY - landY > 8f))
                                {
                                    ry = tileY - (py + height);
                                    num6 = tileY;
                                }
                            }
                        }
                    }
                    else if (px + width <= tileX && !t.solidTop)  // 左碰（L1944，带邻居 slope 2/4 hoik 检查）
                    {
                        if (i < 1 || (SlopeAt(i - 1, j) != 2 && SlopeAt(i - 1, j) != 4))
                        {
                            num = i; num2 = j;
                            if (num2 != num4) rx = tileX - (px + width);
                            if (num3 == num) ry = tvy;
                        }
                    }
                    else if (px >= tileX + 16f && !t.solidTop)    // 右碰（L1958，邻居 slope 1/3）
                    {
                        if (SlopeAt(i + 1, j) != 1 && SlopeAt(i + 1, j) != 3)
                        {
                            num = i; num2 = j;
                            if (num2 != num4) rx = tileX + 16f - px;
                            if (num3 == num) ry = tvy;
                        }
                    }
                    else if (py >= tileY + tileH && !t.solidTop)  // 撞头（L1972）
                    {
                        collUp = true;
                        num3 = i; num4 = j;
                        ry = tileY + tileH - py + 0.01f;
                        if (num4 == num2) rx = tvx;
                    }
                }
            }
            vx = rx; vy = ry;
        }

        // ═══ WalkDownSlope（Collision.cs L1376-1457 1:1）：走下坡贴地 ═══
        void WalkDownSlope(ref float x, ref float y, ref float vx, ref float vy)
        {
            if (vy != 0.4f) return;   // 官方 velocity.Y == gravity（落地帧才走下坡）
            int v1 = (int)(x / 16f);
            int v2 = (int)((x + 20f) / 16f);
            int v3 = (int)((y + 42f + 4f) / 16f);
            if (v1 < 0) v1 = 0; if (v2 > _map.Width - 1) v2 = _map.Width - 1;
            if (v3 < 0) v3 = 0; if (v3 > _map.Height - 3) v3 = _map.Height - 3;
            float num = (v3 + 3) * 16f;
            int num2 = -1, num3 = -1;
            int num4 = vx < 0f ? 2 : 1;
            for (int i = v1; i <= v2; i++)
            {
                for (int j = v3; j <= v3 + 1; j++)
                {
                    var t = GetTileShape(i, j);
                    if (!t.exists || (!t.solid && !t.solidTop)) continue;
                    float num5 = j * 16f;
                    if (t.halfBrick) num5 += 8f;
                    if (!AabbIntersect(i * 16f, j * 16f - 17f, 16f, 16f, x, y, 20f, 42f) || !(num5 <= num)) continue;
                    if (num == num5)
                    {
                        if (t.slope == 0) continue;
                        if (num2 != -1 && num3 != -1 && SlopeAt(num2, num3) != 0)
                        {
                            if (t.slope == num4) { num = num5; num2 = i; num3 = j; }
                        }
                        else { num = num5; num2 = i; num3 = j; }
                    }
                    else { num = num5; num2 = i; num3 = j; }
                }
            }
            if (num2 != -1 && num3 != -1)
            {
                int sl = SlopeAt(num2, num3);
                if (sl > 0)
                {
                    float tileX = num2 * 16f, tileY = num3 * 16f;
                    if (sl == 2)
                    {
                        float num9 = tileX + 16f - (x + 20f);
                        if (y + 42f >= tileY + num9 && vx < 0f) vy += Math.Abs(vx);
                    }
                    else if (sl == 1)
                    {
                        float num9 = x - tileX;
                        if (y + 42f >= tileY + num9 && vx > 0f) vy += Math.Abs(vx);
                    }
                }
            }
        }

        // ═══ StepDown（Collision.cs L2903-2953 1:1，gravDir=1）：走下 1 格台阶 ═══
        void StepDown(ref float x, ref float y, ref float vx, ref float vy)
        {
            float vx2 = x + vx;
            float vy2 = (float)Math.Floor((y + 42f) / 16f) * 16f - 42f;
            int v1 = (int)(vx2 / 16f);
            int v2 = (int)((vx2 + 20f) / 16f);
            int v3 = (int)((vy2 + 42f + 4f) / 16f);
            int num4 = 3;   // 42/16=2 余 10 → 3
            float num5 = (v3 + num4) * 16f;
            for (int i = v1; i <= v2; i++)
            {
                for (int j = v3; j <= v3 + 1; j++)
                {
                    if (i < 0 || j < 0 || i >= _map.Width || j >= _map.Height) continue;
                    var t = GetTileShape(i, j);
                    if (t.exists && (t.solid || t.solidTop))
                    {
                        float num9 = j * 16f;
                        if (t.halfBrick) num9 += 8f;
                        if (AabbIntersect(i * 16f, j * 16f - 17f, 16f, 16f, x, y, 20f, 42f) && num9 < num5)
                            num5 = num9;
                    }
                }
            }
            float num10 = num5 - (y + 42f);
            if (num10 > 7f && num10 < 17f)
            {
                y = num5 - 42f;
            }
        }

        // ═══ StepUp（Collision.cs L2955-3106 1:1，gravDir=1, holdsMatching=false, specialChecksMode=0）：自动上 1 格台阶 ═══
        void StepUp(ref float x, ref float y, ref float vx, ref float vy)
        {
            int num = vx < 0f ? -1 : (vx > 0f ? 1 : 0);
            float vx2 = x + vx;
            int num2 = (int)((vx2 + 10f + 11 * num) / 16f);   // width/2=10, (width/2+1)=11
            int num3 = (int)((y + 42f - 1f) / 16f);           // gravDir==1: (y+height-1)/16
            int num4 = 3;
            if (num2 < 0 || num3 < 0 || num2 >= _map.Width || num3 >= _map.Height - 40) return;
            bool flag = true, flag2 = true;
            if (_map.Map[num2, num3] == 0) return;            // 官方 Main.tile==null → return
            for (int i = 1; i < num4 + 2; i++)                // 上方 1..4 格必须在世界内且非未知
            {
                if (num2 < 0 || num3 - i < 0 || num2 >= _map.Width || num3 - i >= _map.Height) return;
                if (_map.Map[num2, num3 - i] == 0) return;
            }
            if (num2 - num < 0 || num3 - num4 < 0 || num2 - num >= _map.Width || num3 - num4 >= _map.Height) return;
            if (_map.Map[num2 - num, num3 - num4] == 0) return;
            for (int j = 2; j < num4 + 1; j++)               // 官方 L2987-2992：上方 2..3 格非实心
            {
                var tt = GetTileShape(num2, num3 - j);
                flag = flag && (!tt.exists || !tt.solid || tt.solidTop);
            }
            var tA = GetTileShape(num2 - num, num3 - num4);
            flag2 = flag2 && (!tA.exists || !tA.solid || tA.solidTop);
            bool flag3 = true, flag4 = true;
            var tB = GetTileShape(num2, num3 - 1);
            var tC = GetTileShape(num2, num3 - (num4 + 1));   // num3-4
            flag3 = flag3 && (!tB.exists || !tB.solid || tB.solidTop ||
                      (tB.slope == 1 && x + 10f > num2 * 16f) ||
                      (tB.slope == 2 && x + 10f < num2 * 16f + 16f) ||
                      (tB.halfBrick && (!tC.exists || !tC.solid || tC.solidTop)));
            var tD = GetTileShape(num2, num3);                // 前方脚底格
            var tE = GetTileShape(num2, num3 - 1);
            bool topSlopeD = tD.slope == 3 || tD.slope == 4;
            flag4 = flag4 && ((tD.exists && (!topSlopeD ||
                      (tD.slope == 1 && x + 10f < num2 * 16f) ||
                      (tD.slope == 2 && x + 10f > num2 * 16f + 16f)) &&
                      (!topSlopeD || y + 42f > num3 * 16f) &&
                      (tD.solid && !tD.solidTop)) ||           // holdsMatching=false 简化
                      (tE.halfBrick && tE.exists));
            flag4 &= !(tD.solidTop && tE.solidTop);
            if (!(num2 * 16f < vx2 + 20f) || !(num2 * 16f + 16f > vx2)) return;
            if (!(flag4 && flag3 && flag && flag2)) return;
            float num5 = num3 * 16f;
            if (HalfBrickAt(num2, num3 - 1)) num5 -= 8f;
            else if (HalfBrickAt(num2, num3)) num5 += 8f;
            if (!(num5 < y + 42f)) return;
            float num6 = y + 42f - num5;
            if (num6 <= 16.1f)
            {
                y = num5 - 42f;   // 官方 position.Y = num5 - height
            }
        }

        // ═══ SlopeCollision（Collision.cs L1459-1630 1:1，SolidTop 近似 Platforms）═══
        void SlopeCollision(ref float x, ref float y, ref float vx, ref float vy, bool fall)
        {
            float py0 = y, py1 = y;    // y / y2（最高/最低修正面，官方 L1471-1472）
            float vx3 = vx, vy3 = vy;  // vector3
            float ox = x, oy = y;      // 快照（官方 Position 进入值）
            float newX = x, newY = y;  // vector2 修正位置累积
            int v1 = (int)(x / 16f) - 1;
            int v2 = (int)((x + 20f) / 16f) + 2;
            int v3 = (int)(y / 16f) - 1;
            int v4 = (int)((y + 42f) / 16f) + 2;
            if (v1 < 0) v1 = 0; if (v2 > _map.Width - 1) v2 = _map.Width - 1;
            if (v3 < 0) v3 = 0; if (v4 > _map.Height - 1) v4 = _map.Height - 1;
            bool[] bits = new bool[5];   // bitsByte[num3]
            for (int i = v1; i < v2; i++)
            {
                for (int j = v3; j < v4; j++)
                {
                    var t = GetTileShape(i, j);
                    if (!t.exists || (!t.solid && !t.solidTop)) continue;
                    float tileX = i * 16f, tileY = j * 16f;
                    int th = 16;
                    if (t.halfBrick) { tileY += 8f; th -= 8; }
                    if (!(x + 20f > tileX) || !(x < tileX + 16f) || !(y + 42f > tileY) || !(y < tileY + th)) continue;
                    bool flag2 = true;
                    if (t.solidTop)   // 官方 TileID.Sets.Platforms
                    {
                        if (vy < 0f) flag2 = false;
                        if (y + 42f < j * 16f || y + 42f - (1f + Math.Abs(vx)) > j * 16f + 16f) flag2 = false;
                        if (((t.slope == 1 && vx >= 0f) || (t.slope == 2 && vx <= 0f)) && (y + 42f) / 16f - 1f == j) flag2 = false;
                    }
                    if (!flag2) continue;
                    bool flag3 = fall && t.solidTop;
                    int sl = t.slope;
                    if (!(x + 20f > tileX) || !(x < tileX + 16f) || !(y + 42f > tileY) || !(y < tileY + 16f)) continue;
                    float num4 = 0f;
                    if (sl == 3 || sl == 4)     // 上坡（顶部斜坡）
                    {
                        num4 = sl == 3 ? x - tileX : tileX + 16f - (x + 20f);
                        if (num4 >= 0f)
                        {
                            if (y <= tileY + 16f - num4)
                            {
                                float num5 = tileY + 16f - y - num4;
                                if (y + num5 > py1)
                                {
                                    newY = y + num5; py1 = newY;
                                    if (vy3 < 0.0101f) vy3 = 0.0101f;
                                    bits[sl] = true;
                                }
                            }
                        }
                        else if (y > tileY)
                        {
                            float num6 = tileY + 16f;
                            if (newY < num6) { newY = num6; if (vy3 < 0.0101f) vy3 = 0.0101f; }
                        }
                    }
                    if (sl != 1 && sl != 2) continue;   // 下坡
                    num4 = sl == 1 ? x - tileX : tileX + 16f - (x + 20f);
                    if (num4 >= 0f)
                    {
                        if (!(y + 42f >= tileY + num4)) continue;
                        float num7 = tileY - (y + 42f) + num4;
                        if (!(y + num7 < py0)) continue;
                        if (flag3) continue;
                        newY = y + num7; py0 = newY;
                        if (vy3 > 0f) vy3 = 0f;
                        bits[sl] = true;
                        continue;
                    }
                    if (t.solidTop && !(y + 42f - 4f - Math.Abs(vx) <= tileY))
                    {
                        continue;
                    }
                    float num8 = tileY - 42f;
                    if (!(newY > num8)) continue;
                    if (flag3) continue;
                    newY = num8;
                    if (vy3 > 0f) vy3 = 0f;
                }
            }
            // 收敛复核（官方 L1611-1630）：用快照位置 + 修正位移再跑一次 TileCollision
            float dvx = newX - ox, dvy = newY - oy;
            float cx = ox, cy = oy, rvx = dvx, rvy = dvy;
            bool cd2 = false, cu2 = false;
            TileCollision(ref cx, ref cy, ref rvx, ref rvy, 20, 42, false, false, ref cd2, ref cu2);
            if (rvy > dvy)
            {
                float num9 = dvy - rvy;
                newY = oy + rvy;
                if (bits[1]) newX = ox - num9;
                if (bits[2]) newX = ox + num9;
                vx3 = 0f; vy3 = 0f;
            }
            else if (rvy < dvy)
            {
                float num10 = rvy - dvy;
                newY = oy + rvy;
                if (bits[3]) newX = ox - num10;
                if (bits[4]) newX = ox + num10;
                vx3 = 0f; vy3 = 0f;
            }
            x = newX; y = newY;
            vx = vx3; vy = vy3;
        }

        // ═══ DryCollision（Player.cs L18976-19054 1:1 骨架，去 mount/水/传送带）═══
        void DryCollision(ref float x, ref float y, ref float vx, ref float vy, bool fallThrough)
        {
            float val = 16f;   // min(16, width-0.5=19.5, height-0.5=41.5)
            float speed = (float)Math.Sqrt(vx * vx + vy * vy);
            if (speed > val)
            {
                // 分段移动（每段 ≤16px）：SlopeDownMovement→StepDown→StepUp→TileCollision→SlopeCollision
                float nix = vx / speed, niy = vy / speed;
                if (vy == 0f) niy = 0f;   // 官方 vector.Y==0 → vector2.Y=0
                float remaining = speed, txAcc = 0f, tyAcc = 0f;
                while (remaining > 0f)
                {
                    float seg = remaining; if (seg > val) seg = val;
                    remaining -= seg;
                    vx = nix * seg; vy = niy * seg;
                    WalkDownSlope(ref x, ref y, ref vx, ref vy);
                    if (Math.Abs(vy - 0.4f) < 1e-4f) StepDown(ref x, ref y, ref vx, ref vy);  // vy==gravity
                    if (vy >= 0.4f && !fallThrough) StepUp(ref x, ref y, ref vx, ref vy);     // vy>=gravity && !controlDown
                    bool cd = false, cu = false;
                    TileCollision(ref x, ref y, ref vx, ref vy, 20, 42, fallThrough, false, ref cd, ref cu);
                    if (cu) _jump = 0;
                    x += vx; y += vy;
                    SlopeCollision(ref x, ref y, ref vx, ref vy, fallThrough);
                    txAcc += vx; tyAcc += vy;
                }
                vx = txAcc; vy = tyAcc;   // 官方 velocity = 累计位移
            }
            else
            {
                bool cd = false, cu = false;
                TileCollision(ref x, ref y, ref vx, ref vy, 20, 42, fallThrough, false, ref cd, ref cu);
                if (cu) _jump = 0;   // 撞头中断跳跃（官方 L22571）
                x += vx; y += vy;
            }
        }

        // ═══ 单子步物理（= 服务器 1 帧 60Hz，Player.Update 顺序：水平→跳跃→重力→碰撞）═══
        void PhysicsSubstep(bool cLeft, bool cRight, bool cJump, bool cDown, float speedScale,
                            ref float x, ref float y, ref float vx, ref float vy)
        {
            const float gravity = 0.4f, jumpSpeed = 5.01f;
            float maxFall = 10f, maxRun = 3f * speedScale, accel = 0.08f * speedScale, slow = 0.2f;
            maxFall += 0.01f;   // 官方每帧（L19737）

            // HorizontalMovement（官方 L16124-16280 去 mount/风 分支）
            if (cLeft && vx > -maxRun) { if (vx > slow) vx -= slow; vx -= accel; }
            else if (cRight && vx < maxRun) { if (vx < -slow) vx += slow; vx += accel; }
            else if (cLeft && vx > -maxRun) { vx -= accel * 0.2f; }
            else if (cRight && vx < maxRun) { vx += accel * 0.2f; }
            else if (vy == 0f)
            {
                if (vx > slow) vx -= slow;
                else if (vx < -slow) vx += slow;
                else vx = 0f;
            }
            else
            {
                if (vx > slow * 0.5f) vx -= slow * 0.5f;
                else if (vx < -slow * 0.5f) vx += slow * 0.5f;
                else vx = 0f;
            }

            // JumpMovement（官方 L16763-16844）
            if (cJump)
            {
                if (_jump > 0)
                {
                    if (vy == 0f) _jump = 0;
                    else { vy = -jumpSpeed; _jump--; }   // 升力帧：重设非累加
                }
                else if (vy == 0f && _jumpCanPress) { vy = -jumpSpeed; _jump = 15; _jumpCanPress = false; }
            }
            else _jumpCanPress = true;

            // 重力 + 限速（官方 L21882/21889）
            vy += gravity;
            if (vy > maxFall) vy = maxFall;

            // 碰撞（DryCollision 内含 TileCollision/StepUp/StepDown/WalkDownSlope/SlopeCollision）
            DryCollision(ref x, ref y, ref vx, ref vy, cDown);

            // 落地 = vy==0（官方语义）；服务器说悬空（本地 Map 滞后）→ 不站
            _grounded = (vy == 0f) && !(_srvY - y > 8f);
        }

        // ═══ 对外接口：每 50ms tick 调一次，内部跑 3 子步进 = 服务器 3 帧（60Hz）═══
        // moveDir: -1/0/+1 水平意图；speedScale: 速度缩放（1=服务器 maxRunSpeed 3f 权威值）
        // wantJump: 跳跃意图（按住直到升力耗尽或松开；起跳后需松开再按，防服务器 autoJump 连跳）
        // controlDown: 按下方向（fallThrough 穿平台/下挖用）
        // 返回是否落地；跳跃按住位写入 _jumpHeld（发包用，服务器侧同步）
        bool PhysicsStep(float moveDir, float speedScale, bool wantJump, bool controlDown,
                         ref float x, ref float y)
        {
            bool cLeft = moveDir < 0f, cRight = moveDir > 0f;
            bool cJump = wantJump && (_jump > 0 || _jumpCanPress);
            _jumpHeld = cJump;   // 本 tick 3 子步与服务器 controlJump 位同步
            for (int i = 0; i < 3; i++)
                PhysicsSubstep(cLeft, cRight, cJump, controlDown, speedScale, ref x, ref y, ref _vx, ref _vy);
            if (!wantJump) _jumpCanPress = true;   // 松开跳跃 → 允许下次起跳
            return _grounded;
        }


        // 可挖物判定（下挖脚下用）：真墙 / 平台 / Sign 告示牌 / 树 —— 都挖掉
        // 注：Sign(85 等) 官方 tileSolid=false 导致 Map=1，但玩家能站能挖，必须单独识别
        bool IsMineable(int tx, int ty)
        {
            if (tx < 0 || ty < 0 || tx >= _map.Width || ty >= _map.Height) return false;
            if (_map.Map[tx, ty] == 2) return true;   // 真墙（Map 已正确标记）
            int t = _map.TypeMap[tx, ty];
            if (t <= 0) return false;                     // 未加载/空气
            if (TileTable.IsPlatform((ushort)t) || TileTable.IsStandable((ushort)t)) return true;
            return t == 5 || t == 583 || t == 72 || t == 585 || t == 323 || t == 324 || t == 596; // 树类
        }

        // ═══════════ 矿物锁定（识别矿脉 + 自动引导挖掘方向）═══════════
        // Terraria 1.4.5 官方 TileID（ilspycmd Terraria.ID.TileID 核对）：
        // 6铁 7铜 8金 9银 22魔矿 37陨石 58狱石
        // 63蓝宝石 64红宝石 65祖母绿 66黄玉 67紫水晶 68钻石
        // 107钴蓝 108秘银 111精金 166锡 167铅 168钨 169铂
        // 204猩红矿 211绿藻矿 221钯金 222山铜 223钛金
        static readonly HashSet<int> OreTiles = new()
        {
            6,7,8,9,22,37,58,
            63,64,65,66,67,68,
            107,108,111,
            166,167,168,169,
            204,211,221,222,223
        };
        static bool IsOre(int type) => OreTiles.Contains(type);
        // 锁矿状态
        bool _mineLockOre = true;          // 锁定矿物模式（默认开）
        int _oreScanTick = 0;              // 扫描节流（每 100 tick = 5 秒）
        (int X, int Y)? _oreTarget = null; // 当前锁定矿物坐标（tile 格）

        // 每 5 秒在 bot 周围 ±20x(+10..+15) 格窗口扫描最近矿物；挖掉后下轮自动锁下一个
        void ScanOre(float myX, float myY)
        {
            if (--_oreScanTick > 0) return;
            _oreScanTick = 100;
            if (_map.Map == null) return;
            int cx = (int)((myX + 8) / 16f), cy = (int)((myY + 8) / 16f);
            int best = -1, bx = 0, by = 0;
            int r = _oreScanRange;   // ★ 矿脉扫描范围（默认 20 格，可 --scanrange 配置）
            for (int dy = -r / 2; dy <= r; dy++)
                for (int dx = -r; dx <= r; dx++)
                {
                    int tx = cx + dx, ty = cy + dy;
                    if (tx < 0 || ty < 0 || tx >= _map.Width || ty >= _map.Height) continue;
                    if (IsOre(_map.TypeMap[tx, ty]))
                    {
                        int d2 = dx * dx + dy * dy;
                        if (best < 0 || d2 < best) { best = d2; bx = tx; by = ty; }
                    }
                }
            _oreTarget = best >= 0 ? (bx, by) : null;
            if (best >= 0)
                Console.WriteLine($"[{_name}] 🔒 锁定矿物#{_map.TypeMap[bx, by]} @({bx},{by}) 距离={Math.Sqrt(best):F0}格");
        }

        // 锁矿引导：把矿物坐标转成挖掘方向（复用方向系统）——只临时覆盖，挖完恢复手动方向
        // 目标正下方 → 垂直下挖；左/右 → 直挖；左下方/右下方 → 斜挖
        void GuideToOre(float myX, float myY, ref int mineDir)
        {
            if (!_oreTarget.HasValue) return;
            int tx = _oreTarget.Value.X, ty = _oreTarget.Value.Y;
            int cx = (int)((myX + 8) / 16f), cy = (int)((myY + 8) / 16f);
            int ddx = tx - cx, ddy = ty - cy;
            // 目标已被挖掉（本地 TypeMap 变 0/1）→ 立即重扫 + 恢复手动方向
            if (tx >= 0 && ty >= 0 && tx < _map.Width && ty < _map.Height
                && !IsOre(_map.TypeMap[tx, ty]))
            {
                _oreTarget = null; _oreScanTick = 0;
                mineDir = _manualMineDir;   // 挖完当前矿 → 回到用户选的方向（防锁矿引导 zigzag 乱跑）
                return;
            }
            // ★ 距离守卫：矿物超过 6 格不引导——追远矿 = 方向乱跑（用户实报"选右直却乱跑"）。
            //   手动方向优先：bot 按用户方向挖，矿近了（≤6 格）才转头挖掉，挖完自动恢复手动方向。
            if (Math.Abs(ddx) > 6 || ddy > 6)
            {
                mineDir = _manualMineDir;
                return;
            }
            if (Math.Abs(ddx) <= 1 && ddy >= 1) mineDir = 0;        // 正下方
            else if (ddx < 0) mineDir = ddy >= 1 ? 3 : 1;           // 左下斜 / 左直挖
            else if (ddx > 0) mineDir = ddy >= 1 ? 4 : 2;           // 右下斜 / 右直挖
            else mineDir = ddy >= 1 ? 0 : mineDir;                  // 同列：下挖
        }

        // 命令统一入口（stdin 面板指挥 / 游戏内聊天共用）
        // 支持: 挖矿/砍树/打怪/攻击/停止/停/散步/走/拾取/捡/跟随<名>/保护我
        public void ReceiveCommand(string cmd, string authorName = null)
        {
            if (string.IsNullOrEmpty(cmd)) return;
            string c = cmd.Trim();
            if (c.StartsWith("收到") || c.StartsWith("收到")) return; // 忽略 Bot 确认回复（防跨 bot 死循环）
            // ★ 聊天命令必须最先判断（审查修复 2026-08-15）：聊天内容含"打/挖/走/捡/砍"等动作词时
            //   会被下方 mine2/attack2/walk2 分支拦截（如"聊天 帮我打怪"→误开打怪模式，聊天失效）。
            //   StartsWith 精确前缀优先，动作词分支只匹配剩下的真实命令。
            if (c.StartsWith("聊天") || c.StartsWith("说") || c.StartsWith("say"))
            {
                int fi3 = c.IndexOf(' ');
                string msg = fi3 > 0 ? c.Substring(fi3 + 1).Trim() : "";
                if (msg.Length > 0) { SendChat(msg); Console.WriteLine($"[{_name}] 📢 聊天: {msg}"); }
                return;
            }
            // ★ 模式互斥（用户实报 2026-08-13："跟随 lanu"后光环被弄乱）：任何非光环命令 → 关闭破坏光环。
            //   否则光环分支（主循环优先于跟随）会一直占住，跟随/散步命令看似"没生效"。
            if (!(c.StartsWith("光环") || c.StartsWith("aura"))) _auraMode = false;
            // ★ 散步破坏分支提前（审查修复 2026-08-15）：原"散步挖"别名含"挖"字会被 mine2 分支
            //   拦截成挖矿命令（散步破坏开关永远失效）——散步破坏判断提到所有动作词分支之前。
            if (c.StartsWith("散步破坏") || c.StartsWith("散步挖") || c.StartsWith("walkbreak"))
            {
                _walkBreak = !c.Contains("不") && !c.Contains("off") && !c.Contains("关");
                SendChat($"{_name}: 散步破坏 → {(_walkBreak ? "开（撞墙挖穿前进）" : "关（撞墙换向，不破坏地形）")} 🚶");
                Console.WriteLine($"[{_name}] 📢 命令: 散步破坏 {_walkBreak}");
                return;
            }
            bool mine2 = c.Contains("挖矿") || c.Contains("mine") || c.Contains("挖");
            bool chop = c.Contains("砍树") || c.Contains("chop") || c.Contains("砍");
            bool attack2 = c.Contains("打怪") || c.Contains("攻击") || c.Contains("attack") || c.Contains("打");
            bool stop = c.Contains("停止") || c.Contains("停") || c.Contains("stop") || c.Contains("站住");
            bool walk2 = c.Contains("散步") || c.Contains("走") || c.Contains("walk");
            bool follow = c.Contains("跟随") || c.Contains("follow") || c.Contains("保护") || c.Contains("跟我");
            bool pickup = c.Contains("拾取") || c.Contains("捡") || c.Contains("pickup");
            // 锁矿开关（独立触发：锁矿 / 挖矿 锁矿 / 不锁矿 / 解锁）
            string cl2 = c.ToLowerInvariant();
            bool lockOre = c.Contains("锁矿") || cl2.Contains("lockore");
            bool unlockOre = c.Contains("不锁") || c.Contains("解锁") || cl2.Contains("unlock");
            bool snakeCmd = c.Contains("蛇形") || cl2.Contains("minesnake") || cl2.Contains("snake");

            if (mine2 || chop || lockOre || unlockOre || snakeCmd)
            {
                // ★ 方向解析：挖矿 <方向>（面板方向盘热切换 / 聊天命令）
                //   左下/右下斜挖 > 垂直下挖 > 左/右直挖（先判斜挖防"左"误匹配"左下"）
                int dir = -1;
                string cl = c.ToLowerInvariant();
                if (!lockOre && !unlockOre)
                {
                    if (cl.Contains("左下") || cl.Contains("downleft") || cl.Contains("斜下左")) dir = 3;
                    else if (cl.Contains("右下") || cl.Contains("downright") || cl.Contains("斜下右")) dir = 4;
                    else if (cl.Contains("垂直") || cl.Contains("下挖") || cl.Contains("向下") || cl.Contains(" down") || cl.EndsWith("down")) dir = 0;   // ★ 修英文 down（原 cl=="down" 匹配整条命令永假）
                    else if (cl.Contains("左")) dir = 1;
                    else if (cl.Contains("右")) dir = 2;
                }
                // ★ 蛇形自动换向开关（"蛇形"开 / "不蛇形"关，与方向独立）
                if (snakeCmd)
                {
                    _mineSnake = !(c.Contains("不蛇形") || cl2.Contains("nosnake"));
                    Console.WriteLine($"[{_name}] 📢 命令: 蛇形换向 {(_mineSnake ? "开启" : "关闭")}");
                    SendChat($"{_name}: 收到！蛇形换向{(_mineSnake ? "开启" : "关闭")} 🐍");
                }
                lock (_stateLock) { _mine = true; _attack = false; _walk = true; _followName = null; }
                if (lockOre)
                {
                    _mineLockOre = true; _oreScanTick = 0;   // 立即重扫
                    SendChat($"{_name}: 收到！锁定矿物 🔒");
                    Console.WriteLine($"[{_name}] 📢 命令: 锁矿开启");
                }
                else if (unlockOre)
                {
                    _mineLockOre = false; _oreTarget = null;
                    SendChat($"{_name}: 收到！停止锁矿，按方向盲挖");
                    Console.WriteLine($"[{_name}] 📢 命令: 锁矿关闭");
                }
                else if (dir >= 0)
                {
                    // 切换方向：重置挖矿计数；切到下挖时重新计深度起点
                    // ★ 手动切方向 = 用户明确意图 → 关闭锁矿引导（否则 GuideToOre 每帧把方向改回矿脉方向，
                    //   面板方向盘/命令"挖矿 左"等完全无效——实测 Bot_1 切"左直挖"被 🔒矿#6 引导带走）
                    _mineDir = dir;
                    _manualMineDir = dir;   // 记录手动方向（锁矿挖完当前矿后恢复用）
                    _mineLockOre = false; _oreTarget = null; _oreScanTick = 0;
                    _mineRun = 0; _mineDrop = 0; _minePause = 0; _mineTarget = 0;
                    if (dir == 0) _mineStartY = 0;
                    string dn = MineDirName(dir);
                    SendChat($"{_name}: 收到！开始{dn} ⛏️");
                    Console.WriteLine($"[{_name}] 📢 命令: 挖矿方向 -> {dn}");
                }
                else
                {
                    SendChat($"{_name}: 收到！开始挖矿砍树 ⛏️");
                    Console.WriteLine($"[{_name}] 📢 命令: 挖矿模式开启");
                }
            }
            else if (attack2)
            {
                lock (_stateLock) { _mine = false; _attack = true; _walk = true; _followName = null; }
                SendChat($"{_name}: 收到！开始猎杀 ⚔️");
                Console.WriteLine($"[{_name}] 📢 命令: 攻击模式开启");
            }
            else if (c.StartsWith("索敌") || c.StartsWith("范围"))
            {
                // ★ 打怪索敌范围调节（用户要求 2026-08-13）："索敌 120" / "索敌范围 50"
                var pp = c.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (pp.Length >= 2 && int.TryParse(pp[1], out int r))
                {
                    _attackRange = Math.Clamp(r, 20, 300);
                    SendChat($"{_name}: 打怪索敌范围 → {_attackRange} 格 🎯");
                    Console.WriteLine($"[{_name}] 📢 命令: 索敌范围 {_attackRange}");
                }
            }
            else if (c.StartsWith("矿脉") || c.StartsWith("扫描"))
            {
                // ★ 挖矿范围调节（用户要求 2026-08-13）："矿脉 40"（矿脉扫描范围）
                var pp = c.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (pp.Length >= 2 && int.TryParse(pp[1], out int r))
                {
                    _oreScanRange = Math.Clamp(r, 5, 100);
                    SendChat($"{_name}: 矿脉扫描范围 → {_oreScanRange} 格 ⛏️");
                    Console.WriteLine($"[{_name}] 📢 命令: 矿脉扫描范围 {_oreScanRange}");
                }
            }
            else if (c.StartsWith("深度"))
            {
                // ★ 挖矿深度调节（用户要求 2026-08-13）："深度 120"（垂直下挖深度，挖满转横向）
                var pp = c.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (pp.Length >= 2 && int.TryParse(pp[1], out int r))
                {
                    _mineDepthLimit = Math.Clamp(r, 10, 400);
                    SendChat($"{_name}: 下挖深度 → {_mineDepthLimit} 格 ⛏️");
                    Console.WriteLine($"[{_name}] 📢 命令: 下挖深度 {_mineDepthLimit}");
                }
            }
            else if (c.StartsWith("宽度") || c.StartsWith("挖宽"))
            {
                // ★ 挖矿破坏宽度调节（用户要求 2026-08-13）："宽度 5"（面前破坏列数）
                var pp = c.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (pp.Length >= 2 && int.TryParse(pp[1], out int r))
                {
                    _mineWidth = Math.Clamp(r, 1, 7);
                    SendChat($"{_name}: 挖矿破坏宽度 → {_mineWidth} 列 ⛏️");
                    Console.WriteLine($"[{_name}] 📢 命令: 挖矿破坏宽度 {_mineWidth}");
                }
            }
            else if (stop)
            {
                lock (_stateLock) { _mine = false; _attack = false; _walk = false; _followName = null; }
                // ★ 修复（逻辑审查 2026-08-15）：定向移动残留——"向左走 10"后发"停止"，原实现不清
                //   _cmdMoveLeft → 定向移动分支（不检查 _walk）继续走完剩余秒数 = "停止失效"。必须清零。
                _cmdMoveLeft = 0; _cmdMoveDir = 0;
                SendChat($"{_name}: 收到！原地待命 🧍");
                Console.WriteLine($"[{_name}] 📢 命令: 停止");
            }
            else if (c.StartsWith("向左走") || c.StartsWith("向右走") || c.StartsWith("左走") || c.StartsWith("右走"))
            {
                // ★ 定向移动（先走到清好的路/指定位置再干活）："向左走 8"（秒，默认 5）
                float secs = 5f;
                var pp = c.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (pp.Length >= 2 && float.TryParse(pp[1], out float s0)) secs = s0;
                _cmdMoveDir = c.Contains("左") ? -1 : 1;
                _cmdMoveLeft = Math.Max(10, (int)(secs * 20));
                lock (_stateLock) { _mine = false; _attack = false; _walk = false; _followName = null; }
                Console.WriteLine($"[{_name}] 🚶 定向移动 {( _cmdMoveDir < 0 ? "左" : "右")} {secs} 秒");
                SendChat($"{_name}: 收到！向{( _cmdMoveDir < 0 ? "左" : "右")}移动 {secs} 秒 🚶");
            }
            else if (walk2)
            {
                lock (_stateLock) { _mine = false; _attack = false; _walk = true; _followName = null; }
                SendChat($"{_name}: 收到！开始散步 🚶");
                Console.WriteLine($"[{_name}] 📢 命令: 散步模式");
            }
            else if (pickup)
            {
                lock (_stateLock) { _mine = false; _attack = false; _walk = true; _followName = null; }
                SendChat($"{_name}: 收到！开始捡东西 🧺");
                Console.WriteLine($"[{_name}] 📢 命令: 拾取模式");
            }
            else if (c.StartsWith("传送坐标") || c.StartsWith("传坐标") || c.StartsWith("goto"))
            {
                // ★ 直接传送到指定坐标——★ 必须放在 c.Contains("传送") 分支【之前】！
                //   （"传送坐标 10000 3000" 含"传送"二字会被上面"传送到玩家"分支先拦截 = 历史 bug）
                //   ★ 改走 _tpTarget 本地瞬移（SendTeleport(65) 被 TShock 拦，实测无效）：
                //   服务器 case13 无条件接受 position → 下一帧发包即生效。如"传送坐标 10000 3000"
                var parts = c.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 && float.TryParse(parts[1], out float txx) && float.TryParse(parts[2], out float tyy))
                {
                    // ★ 审查修复（2026-08-15）：传送坐标 clamp 到地图范围——超界坐标服务器 case13 会拉回/拒绝
                    txx = Math.Clamp(txx, 16f, (_map.Width - 2) * 16f);
                    tyy = Math.Clamp(tyy, 16f, (_map.Height - 2) * 16f);
                    _tpTarget = (txx, tyy);
                    Console.WriteLine($"[{_name}] 📡 传送坐标 -> ({txx:F0},{tyy:F0})（本地瞬移）");
                    SendChat($"{_name}: 已传送 ({txx:F0},{tyy:F0}) 📡");
                }
            }
            else if (c.Contains("传送") || cl2.StartsWith("tp ") || cl2 == "tp")
            {
                // ★ 传送：传送到指定玩家周围（纯客户端 Teleport(65) 包，无需服务器插件/配置；
                //   是否被接受取决于 TShock 是否给本账号 tshock.rod 权限——被拦时服务器会拉回并提示）
                string tgt = null;
                foreach (var kw in new[] { "传送到", "传送", "tp" })
                {
                    int fi = c.IndexOf(kw, StringComparison.OrdinalIgnoreCase);
                    if (fi >= 0) { tgt = c.Substring(fi + kw.Length).Trim().Trim('我', ' ', '，', ','); if (tgt.Length > 0) break; }
                }
                if (tgt == null) tgt = authorName ?? "lanu";   // 聊天"传送"→ 传说话者；面板 → 默认 lanu（原拼错 laun 匹配不到，跟错人）
                bool found = false;
                foreach (var kv in _players)
                {
                    if (kv.Value.Name == tgt)
                    {
                        // ★ 位置未知（视野外，坐标停 (0,0)）→ 拒绝传送，防止传到地图角落（用户实报乱跑）
                        if (kv.Value.Ticks == 0)
                        {
                            Console.WriteLine($"[{_name}] ❌ 传送目标 {tgt} 位置未知（不在视野内），请靠近后再试");
                            SendChat($"{_name}: {tgt} 位置未知，传不了（靠近后再试）");
                            found = true;
                            break;
                        }
                        // 目标右侧 2 格（周围偏移）
                        SendTeleport(kv.Value.X + 32f, kv.Value.Y);
                        // ★ 锁定在玩家身上：传送后自动进入跟随模式——目标移动 bot 持续锁定跟随
                        lock (_stateLock) { _mine = false; _attack = false; _walk = false; _followName = tgt; }
                        _followStopped = false;
                        _followOffsetX = (Math.Abs(_name.GetHashCode()) % 2 == 0) ? -16f : 16f;   // 散布偏移（按自己名字哈希 ±16px 防重叠）
                        Console.WriteLine($"[{_name}] 📡 传送 -> {tgt} ({kv.Value.X:F0},{kv.Value.Y:F0})，已锁定跟随");
                        SendChat($"{_name}: 传送到 {tgt} 旁边并锁定跟随 📡");
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    Console.WriteLine($"[{_name}] ❌ 传送目标 {tgt} 不在线/未同步");
                    SendChat($"{_name}: 找不到玩家 {tgt}");
                }
            }
            else if (c.StartsWith("跟随破坏") || c.StartsWith("跟随挖") || c.StartsWith("followbreak"))
            {
                // ★ 跟随破坏开关（用户要求 2026-08-15）："跟随破坏"开 / "跟随破坏 关" / "跟随不破坏"关
                _followBreak = !c.Contains("不") && !c.Contains("off") && !c.Contains("关");
                SendChat($"{_name}: 跟随破坏 → {(_followBreak ? "开（挖穿阻挡前进）" : "关（纯走不破坏，卡墙等待）")} 🚶");
                Console.WriteLine($"[{_name}] 📢 命令: 跟随破坏 {_followBreak}");
            }
            else if (follow)
            {
                // 提取目标玩家名：跟随 lanu / 保护我 / follow xyz
                string target = null;
                int fi = -1;
                foreach (var kw in new[] { "跟随", "保护", "follow", "跟我" })
                {
                    fi = c.IndexOf(kw, StringComparison.OrdinalIgnoreCase);
                    if (fi >= 0)
                    {
                        string rest = c.Substring(fi + kw.Length).Trim().Trim('我', ' ', '，', ',');
                        if (rest.Length > 0) target = rest;
                        break;
                    }
                }
                if (target == null) target = authorName ?? "lanu"; // 没指定 → 跟随说话者（聊天"跟随我"）；无作者（面板）→ 默认 laun（原拼错 lanu → 匹配不到 → 原地等待不跟随，用户实报）
                lock (_stateLock) { _mine = false; _attack = false; _walk = false; _followName = target; }
                _followStopped = false;
                _followOffsetX = (Math.Abs(_name.GetHashCode()) % 2 == 0) ? -16f : 16f;   // 散布偏移（按自己名字哈希 ±16px 防重叠）
                SendChat($"{_name}: 收到！跟随 {target} 🚶‍♂️");
                Console.WriteLine($"[{_name}] 📢 命令: 跟随 {target}");
            }
            else if (c.StartsWith("光环") || c.StartsWith("aura"))
            {
                // ★ 破坏光环（2026-08-13 用户新功能）：bot 锁定中心玩家，站在"中心+半径×角度"的环上，
                //   自动破坏脚下 3×3 方块；玩家移动则持续跟随保持光环；半径可随时调。
                //   命令："光环"（开，默认 R=5）/ "光环 8"（开并设半径）/ "光环 8 lanu"（指定中心）/
                //        "光环关" / "光环 0"（关）
                var pp = c.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                bool turnOff = c.Contains("关") || c.Contains("off") || (pp.Length >= 2 && pp[1] == "0");
                if (turnOff)
                {
                    _auraMode = false;
                    lock (_stateLock) { _followName = null; }
                    SendChat($"{_name}: 破坏光环已关闭 ⭕");
                    Console.WriteLine($"[{_name}] 📢 命令: 破坏光环关闭");
                }
                else
                {
                    _auraMode = true;
                    float rad = _auraRadius;
                    for (int i = 1; i < pp.Length; i++)
                        if (float.TryParse(pp[i], out float v)) { rad = v; break; }
                    _auraRadius = Math.Clamp(rad, 2f, 40f);
                    // 中心玩家：非数字 token（默认 lanu）
                    string center = "lanu";
                    foreach (var tk in pp)
                        if (tk != "光环" && tk != "aura" && tk != "半径" && tk != "开" && !float.TryParse(tk, out _)) center = tk;
                    lock (_stateLock) { _mine = false; _attack = false; _walk = false; _followName = center; }
                    _followStopped = false;
                    SendChat($"{_name}: 破坏光环开启，半径 {_auraRadius:F0} 格，中心 {center} ⭕");
                    Console.WriteLine($"[{_name}] 📢 命令: 破坏光环 R={_auraRadius:F0} 中心={center}");
                }
            }
            else if (c.StartsWith("聊天") || c.StartsWith("说") || c.StartsWith("say"))
            {
                // 聊天命令已在 ReceiveCommand 开头处理（提前避免动作词拦截），此处为兜底不应到达
                int fi3 = c.IndexOf(' ');
                string msg = fi3 > 0 ? c.Substring(fi3 + 1).Trim() : "";
                if (msg.Length > 0) { SendChat(msg); Console.WriteLine($"[{_name}] 📢 聊天: {msg}"); }
            }
        }

        // 每 2 秒输出结构化状态（面板监控解析用），单行 JSON
        void EmitState(float x, float y)
        {
            try
            {
                // 面板显示策略：
                // - SSC 登录模式（有密码）：主背包(0-49)用声明值——登录后声明被服务器
                //   StoreSlot 接受=真实值；装备槽(50+)用服务器广播值（SSC 会同步装备）
                // - 游客：显示服务器广播的真实槽位（初始装备/空背包）
                bool sscMode = _pass.Length > 0;
                int GetSlot(int slot, int fallback)
                {
                    if (sscMode && slot < 50) return fallback; // 登录模式主背包=声明值
                    return _serverSlots.TryGetValue(slot, out var v) && v > 0 ? v : fallback;
                }
                var inv = new List<object>();
                if (sscMode)
                {
                    for (int i = 0; i < _inventory.Length; i++)
                        if (_inventory[i] > 0)
                            inv.Add(new { id = _inventory[i], name = ItemName(_inventory[i]), slot = i });
                }
                else
                {
                    bool hasRealInv = _serverSlots.Any(kv => kv.Key < 50 && kv.Value > 0);
                    if (hasRealInv)
                    {
                        foreach (var kv in _serverSlots.OrderBy(kv => kv.Key))
                            if (kv.Key < 50 && kv.Value > 0)
                                inv.Add(new { id = kv.Value, name = ItemName(kv.Value), slot = kv.Key });
                    }
                    else
                    {
                        for (int i = 0; i < _inventory.Length; i++)
                            if (_inventory[i] > 0)
                                inv.Add(new { id = _inventory[i], name = ItemName(_inventory[i]), slot = i });
                    }
                }
                string mode, target;
                lock (_stateLock) { mode = _mode; target = _targetText; }
                // TerraCommander bridge: compact, read-only summaries for the LLM commander (no extra protocol traffic).
                int nowMs = Environment.TickCount;
                var nearbyNpcs = _npcs
                    .Where(kv => kv.Value.Life > 0 && unchecked(nowMs - kv.Value.Ticks) <= 3000)
                    .Select(kv => new {
                        id = kv.Key,
                        type = (int)kv.Value.Type,
                        life = kv.Value.Life,
                        dx = Math.Round(kv.Value.X - x, 0),
                        dy = Math.Round(kv.Value.Y - y, 0),
                        distTiles = Math.Round(Math.Sqrt((kv.Value.X - x) * (kv.Value.X - x) + (kv.Value.Y - y) * (kv.Value.Y - y)) / 16.0, 1)
                    })
                    .OrderBy(n => n.distTiles).Take(16).ToList();
                var nearbyPlayers = _players
                    .Select(kv => new {
                        name = kv.Value.Name,
                        x = (int)kv.Value.X, y = (int)kv.Value.Y,
                        known = kv.Value.Ticks != 0
                    }).ToList();
                var nearbyItems = _items
                    .Where(kv => Math.Abs(kv.Value.X - x) <= 30f * 16f && Math.Abs(kv.Value.Y - y) <= 30f * 16f)
                    .Select(kv => new {
                        id = kv.Key,
                        type = (int)kv.Value.Type,
                        name = ItemName(kv.Value.Type),
                        stack = (int)kv.Value.Stack,
                        distTiles = Math.Round(Math.Sqrt((kv.Value.X - x) * (kv.Value.X - x) + (kv.Value.Y - y) * (kv.Value.Y - y)) / 16.0, 1)
                    })
                    .OrderBy(n => n.distTiles).Take(12).ToList();
                var st = new
                {
                    name = _name,
                    server = _serverName,
                    mode,
                    x = (int)x, y = (int)y,
                    tileX = (int)(x / 16f), tileY = (int)(y / 16f),
                    worldWidth = _map.Width, worldHeight = _map.Height,
                    life = _life, maxLife = _maxLife,
                    mineDir = _mineDir,            // 面板方向盘显示当前方向用
                    lockOre = _mineLockOre,        // 面板显示锁矿状态用
                    realSlots = _serverSlots.Count, // 服务器真实槽位数（>0 = 登录后声明被接受）
                    weapon = ItemName(GetSlot(0, _weaponId)),
                    helmet = ItemName(GetSlot(50, _helmetId)),
                    chest = ItemName(GetSlot(51, _chestId)),
                    legs = ItemName(GetSlot(52, _legsId)),
                    inv,
                    buffs = _buffs.ConvertAll(BuffName),
                    nearbyNpcs,
                    nearbyPlayers,
                    nearbyItems,
                    target
                };
                Console.WriteLine("STATE: " + System.Text.Json.JsonSerializer.Serialize(st));
            }
            catch { }
        }

        static string ItemName(int id) => ItemNames.TryGetValue(id, out var n) ? n : $"#{id}";
        static string BuffName(int id) => BuffNames.TryGetValue(id, out var n) ? n : $"#{id}";
        // 挖矿方向显示名（面板/日志/聊天共用）
        static string MineDirName(int d) => d switch { 1 => "左直挖", 2 => "右直挖", 3 => "左下斜挖", 4 => "右下斜挖", _ => "垂直下挖" };

        // 最小登录流程
        public bool Join(int keepAliveSeconds = 30)
        {
            // 1. Connect Request [1]: String "Terraria319"
            using var ms1 = new MemoryStream();
            using (var bw1 = new BinaryWriter(ms1, Encoding.UTF8, true))
                Proto.WriteString(bw1, "Terraria329");
            Proto.SendPacket(_bw, 1, ms1.ToArray());
            Console.WriteLine("[Bot] 已发送 Connect Request (Terraria329)");

            // 2. 读服务器响应（最多 40 个包）
            byte joinedPid = 0; // 服务器分配的玩家槽位
            bool dumpMode = Environment.GetEnvironmentVariable("BOT_DUMP") == "1";
            for (int i = 0; i < 40; i++)
            {
                _tcp.ReceiveTimeout = 6000;
                if (dumpMode)
                {
                    // dump 模式: 不按包解析, 直接读原始字节
                    byte[] raw = new byte[1024];
                    int n = _ns.Read(raw, 0, raw.Length);
                    Console.WriteLine($"[DUMP] 读取 {n} 字节: {BitConverter.ToString(raw, 0, Math.Min(n, 120))}");
                    if (n <= 0) { Console.WriteLine("[DUMP] 连接关闭"); break; }
                    continue;
                }
                (byte type, byte[] payload) = Proto.ReadPacket(_br);
                Console.WriteLine($"[Bot] 收到包 type={type} 长度={payload.Length}");

                switch (type)
                {
                    case 2: // Disconnect / Fatal Error (payload = NetworkText)
                        Console.WriteLine($"[Bot] ⚠️ 服务器拒绝: {ReadNetworkText(payload)}");
                        return false;

                    case 3: // Set User Slot [3]: PlayerId(1) + Flags(1)
                        if (payload.Length >= 2)
                        {
                            joinedPid = payload[0];
                            Console.WriteLine($"[Bot] ✅ 服务器分配 PlayerSlot={joinedPid}，继续登录...");
                            // 发 Client UUID [68]: String（固定 UUID，UUID 自动登录服务器免密码）
                            // 基于名字派生，保证每次进服同一 UUID → 服务器自动登录 → 背包/装备真实生效
                            string uuid = new Guid(System.Security.Cryptography.MD5.HashData(
                                Encoding.UTF8.GetBytes("terraria-bot:" + _name))).ToString("D");
                            using var msU = new MemoryStream();
                            using (var bwU = new BinaryWriter(msU, Encoding.UTF8, true))
                                Proto.WriteString(bwU, uuid);
                            Proto.SendPacket(_bw, 68, msU.ToArray());
                            Console.WriteLine($"[Bot] 已发送 ClientUUID (固定: {uuid.Substring(0, 8)}...)");

                            // 发 Player Info [4]
                            SendPlayerInfo(joinedPid);
                            Console.WriteLine("[Bot] 已发送 Player Info");

                            // 主动发 ContinueConnecting2 (网络ID=6) → 触发 TShock 发 WorldInfo
                            Proto.SendRaw(_bw, 6);
                            Console.WriteLine("[Bot] 已主动发送 ContinueConnecting2 (type=6)");
                        }
                        break;

                    case 37: // Request Password
                        Console.WriteLine("[Bot] 🔑 服务器要求密码 (可能服务器设了密码)");
                        break;

                    case 9: // Status / 加载进度
                        using (var br9 = new BinaryReader(new MemoryStream(payload)))
                        {
                            string st = Proto.ReadString(br9);
                            int prog = br9.ReadInt32();
                            Console.WriteLine($"[Bot] 加载状态: {st} ({prog}%)");
                        }
                        break;

                    case 0: // ContinueConnecting (服务器要求继续)
                        Console.WriteLine($"[Bot] ContinueConnecting 收到 {payload.Length} 字节");
                        // 发 ContinueConnecting2 (网络ID=6) 空包 → 触发 TShock 发 WorldInfo
                        Proto.SendRaw(_bw, 6);
                        Console.WriteLine("[Bot] 已发送 ContinueConnecting2 (type=6)");
                        break;

                    case 7: // World Info [7]
                        if (payload.Length == 0)
                        {
                            Console.WriteLine("[Bot] ⚠️ WorldInfo 长度为 0（包解析可能错位）");
                            break;
                        }
                        using (var br7 = new BinaryReader(new MemoryStream(payload)))
                        {
                            br7.ReadInt32();      // Time
                            br7.ReadByte();       // DayAndMoon
                            br7.ReadByte();       // MoonPhase
                            short maxTX = br7.ReadInt16();  // MaxTilesX
                            short maxTY = br7.ReadInt16();  // MaxTilesY
                            short sx = br7.ReadInt16();  // SpawnX
                            short sy = br7.ReadInt16();  // SpawnY
                            // ★ 保存出生点像素坐标（世界底守卫/传送命令瞬移回出生点用）——
                            //   之前缺失 → 守卫 _spawnPX==0 → 只"强制复位"不瞬移 → bot 永坠虚空（实测）
                            _spawnPX = sx * 16f; _spawnPY = sy * 16f;
                            br7.ReadInt16();      // WorldSurface
                            br7.ReadInt16();      // RockLayer
                            br7.ReadInt32();      // WorldID
                            string worldName = Proto.ReadString(br7);
                            Console.WriteLine($"🎉🎉 [Bot] 成功进入世界: 「{worldName}」 (玩家 {_name})");

                            // ★ SSC 自动检测：WorldInfo 的 Event Info 字节 bit6(64) = Server Side Character
                            // 顺序解析 Event Info 之前的固定字段（wiki 1.4.5.6 结构），解析失败则保持手动 --pass
                            try
                            {
                                br7.ReadByte();      // Game Mode
                                br7.ReadBytes(16);   // World Unique ID
                                br7.ReadInt64();     // World Generator Version
                                br7.ReadByte();      // Moon Type
                                br7.ReadBytes(4);    // Tree Background 1-4
                                br7.ReadBytes(9);    // 9 种生物群系背景
                                br7.ReadBytes(3);    // Ice/Jungle/Hell Back Style
                                br7.ReadSingle();    // Wind Speed Set
                                br7.ReadByte();      // Cloud Number
                                br7.ReadBytes(12);   // Tree 1-3
                                br7.ReadBytes(4);    // Tree Style 1-4
                                br7.ReadBytes(12);   // Cave Back 1-3
                                br7.ReadBytes(4);    // Cave Back Style 1-4
                                br7.ReadBytes(13);   // Tree Top Style (Forest1-4 + 9 生物群系)
                                br7.ReadSingle();    // Rain
                                byte eventInfo = br7.ReadByte(); // Event Info
                                _sscDetected = (eventInfo & 64) != 0;
                            }
                            catch { _sscDetected = false; }
                            if (_sscDetected)
                            {
                                if (_pass.Length == 0) _pass = "bot123456"; // 默认密码（账号=Bot名）
                                Console.WriteLine($"[Bot] 🧬 检测到 SSC 服务器（角色数据服务端存储）→ 自动注册/登录");
                            }
                            else
                                Console.WriteLine($"[Bot] 非 SSC 服务器（或检测失败），按配置处理");

                            // ★ 初始化世界地图（A* 寻路用）
                            _map.Init(maxTX, maxTY);
                            Console.WriteLine($"[Bot] 🗺️ 世界地图初始化 {maxTX}x{maxTY}");

                            // ★ 发 RequestEssentialTiles (8)：请求出生点 tile 数据
                            using (var msR = new MemoryStream())
                            {
                                using var bwR = new BinaryWriter(msR, Encoding.UTF8, true);
                                bwR.Write((int)sx);   // X (出生点)
                                bwR.Write((int)sy);   // Y
                                bwR.Write((byte)0);   // Team
                                Proto.SendPacket(_bw, 8, msR.ToArray());
                            }
                            Console.WriteLine("[Bot] 已发送 RequestEssentialTiles");

                            // ★ 消费服务器发来的世界数据包（解析 tile 进地图）
                            _tcp.ReceiveTimeout = 4000;
                            int skipCount = 0;
                            var start = DateTime.UtcNow;
                            while ((DateTime.UtcNow - start).TotalSeconds < 3 && skipCount < 40)
                            {
                                try
                                {
                                    var (t2, p2) = Proto.ReadPacket(_br);
                                    skipCount++;
                                    if (t2 == 2) { Console.WriteLine($"[Bot] ⚠️ 被踢: {ReadNetworkText(p2)}"); return false; }
                                    if (t2 == 10) _map.UpdateFromSection(p2);
                                }
                                catch { break; }
                            }
                            Console.WriteLine($"[Bot] 已排空 {skipCount} 个包");

                            // ★ 发 PlayerSpawn (网络ID=12) 完成出生，正式进入世界
                            using (var msS = new MemoryStream())
                            {
                                using var bwS = new BinaryWriter(msS, Encoding.UTF8, true);
                                bwS.Write(joinedPid);   // Player ID
                                bwS.Write(sx);          // Spawn X
                                bwS.Write(sy);          // Spawn Y
                                bwS.Write(0);           // Respawn Timer
                                bwS.Write((short)0);    // PvE Deaths
                                bwS.Write((short)0);    // PvP Deaths
                                bwS.Write((byte)0);     // Team
                                bwS.Write((byte)1);     // Spawn Context: SpawningIntoWorld
                                Proto.SendPacket(_bw, 12, msS.ToArray());
                            }
                            Console.WriteLine("[Bot] 已发送 PlayerSpawn，正式出生");

                            // ★ 声明装备：武器 + 铁套（服务器广播给其他玩家可见）
                            SendEquipment(joinedPid);
                            // ★ 声明背包：多武器 + 药水 + 材料
                            SendInventory(joinedPid);

                            // ★ SSC 自动注册+登录：Bot 名即账号
                            // 触发条件：手动填了 --pass，或自动检测到服务器开启 SSC（WorldInfo Event Info bit6）
                            // 服务器 AllowRegisterAnyUsername=false → 注册必须单密码（账号=玩家名）
                            // 先试 /register（新账号），若已存在会提示"已被占用"，随后 /login 兜底
                            // 登录后客户端声明才被服务器接受 → 背包/装备真实生效
                            if (_pass.Length > 0)
                            {
                                SendChat($"/register {_pass}");
                                Console.WriteLine($"[Bot] 🔑 自动注册({_name}) {_pass}");
                                Thread.Sleep(2500);
                                SendChat($"/login {_pass}");
                                Console.WriteLine($"[Bot] 🔑 已发送登录命令 ({_name})");
                                Thread.Sleep(2500); // 等服务器处理登录
                                Console.WriteLine("[Bot] 登录后重新声明装备背包");
                                SendEquipment(joinedPid);
                                SendInventory(joinedPid);
                                // 登录成功 → 声明被接受（StoreSlot）→ 声明值即真实值。
                                // 清空服务器初始下发的槽位缓存（如 SSC 初始铜装），避免面板显示旧值
                                _serverSlots.Clear();
                                Console.WriteLine("[Bot] 已清除服务器初始槽位缓存（显示声明值=真实值）");
                            }

                            // ★ 进服后持续在线：定期发 PlayerUpdate 维持连接
                            Console.WriteLine("[Bot] 进入存活模式，持续发包维持在线...");

                            // ★ PlayerSpawn 后请求出生点周边 3x3 section 地图（服务器此时才开始发 tile）
                            int secW = 200, secH = 150;
                            for (int sdx = -1; sdx <= 1; sdx++)
                            {
                                for (int sdy = -1; sdy <= 1; sdy++)
                                {
                                    using var msS2 = new MemoryStream();
                                    using var bwS2 = new BinaryWriter(msS2, Encoding.UTF8, true);
                                    bwS2.Write(sx + sdx * secW);
                                    bwS2.Write(sy + sdy * secH);
                                    bwS2.Write((byte)0);
                                    Proto.SendPacket(_bw, 8, msS2.ToArray());
                                }
                            }
                            Console.WriteLine("[Bot] 已请求出生点周边 3x3 区块地图 (A* 寻路)");

                            KeepAlive(joinedPid, sx * 16f, sy * 16f, keepAliveSeconds);
                            _spawnPX = sx * 16f; _spawnPY = sy * 16f;   // ★ 记住出生点（掉出世界后传送回来）
                            // TerraCommander diagnostic: dump server-sent tiles for a column after the run
                            string dumpCol = Environment.GetEnvironmentVariable("BOT_DUMP_COLUMN") ?? "";
                            if (dumpCol.Length > 0 && _map.Map != null)
                            {
                                var dp = dumpCol.Split(',');
                                int dtx = int.Parse(dp[0]), dy0 = int.Parse(dp[1]), dy1 = int.Parse(dp[2]);
                                for (int dty = dy0; dty <= dy1; dty++)
                                    Console.WriteLine($"TILE {dtx},{dty} map={_map.Map[dtx, dty]} type={_map.TypeMap[dtx, dty]} flags={_map.CollFlags[dtx, dty]}");
                            }
                            // TerraCommander diagnostic: compact grid view of server-sent tiles
                            string dumpGrid = Environment.GetEnvironmentVariable("BOT_DUMP_GRID") ?? "";
                            if (dumpGrid.Length > 0 && _map.Map != null)
                            {
                                var gp = dumpGrid.Split(',');
                                int gx0 = int.Parse(gp[0]), gx1 = int.Parse(gp[1]), gy0 = int.Parse(gp[2]), gy1 = int.Parse(gp[3]);
                                for (int gy = gy0; gy <= gy1; gy++)
                                {
                                    var sb = new System.Text.StringBuilder();
                                    for (int gx = gx0; gx <= gx1; gx++)
                                        sb.Append(_map.Map[gx, gy] == 0 ? '?' : _map.Map[gx, gy] == 1 ? '.' : '#');
                                    Console.WriteLine($"GRID y={gy} {sb}");
                                }
                            }
                            return true;
                        }
                        // ★ 修复（全面审查 2026-08-15）：原 `return false;` 不可达（case 38 顺序执行必走
                        //   上方 return true，编译器 CS0162 警告）——删除不可达代码

                    case 49: // Complete Connection and Spawn
                        Console.WriteLine("[Bot] ✅ 服务器确认连接完成");
                        break;

                    default:
                        break;
                }
            }
            Console.WriteLine("[Bot] 握手阶段结束（未收到 WorldInfo，可能流程有差异）");
            return false;
        }

        void SendPlayerInfo(byte pid)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, true);
            bw.Write(pid);              // Player ID
            bw.Write((byte)0);          // Skin Variant
            bw.Write((byte)1);          // Voice Variant (male)
            bw.Write(0f);               // Voice Pitch
            bw.Write((byte)0);          // Hair
            Proto.WriteString(bw, _name); // 玩家名
            bw.Write((byte)0);          // Hair Dye
            bw.Write((ushort)0);        // Accessory Visibility
            bw.Write((byte)0);          // Hide Misc
            bw.Write((byte)255); bw.Write((byte)255); bw.Write((byte)255); // Hair Color
            bw.Write((byte)255); bw.Write((byte)210); bw.Write((byte)180); // Skin Color
            bw.Write((byte)255); bw.Write((byte)255); bw.Write((byte)255); // Eye Color
            bw.Write((byte)255); bw.Write((byte)255); bw.Write((byte)255); // Shirt
            bw.Write((byte)255); bw.Write((byte)255); bw.Write((byte)255); // Undershirt
            bw.Write((byte)255); bw.Write((byte)255); bw.Write((byte)255); // Pants
            bw.Write((byte)255); bw.Write((byte)255); bw.Write((byte)255); // Shoes
            bw.Write((byte)0);          // Difficulty flags
            bw.Write((byte)0);          // Additional Flags 1
            bw.Write((byte)0);          // Additional Flags 2
            Proto.SendPacket(_bw, 4, ms.ToArray());
        }

        public void Close() => _tcp?.Close();
    }

    class Program
    {
        static void Main(string[] args)
        {
            // stdin 指挥通道用 UTF-8（面板 server.js 以 UTF-8 写入中文命令）
            Console.InputEncoding = Encoding.UTF8;
            string host = "127.0.0.1"; // 默认本机，压测目标用 --host 指定
            int port = 8080;
            string name = "BotTest0";
            int botCount = 1;
            int keepAliveSec = 30;
            int chatIntervalSec = 0;
            bool walk = true;
            bool attack = false;
            bool mine = false;
            int mineDir = 0;             // 挖矿方向: 0=下 1=左 2=右 3=左下斜 4=右下斜
            bool lockOre = true;         // 锁定矿物（默认开）
            bool snake = false;          // 蛇形自动换向（默认关=固定方向挖到底）
            string serverName = "server";
            string user = "", pass = "";
            int mineDepth = 80, oreScanRange = 20;   // 下挖深度 / 矿脉扫描范围（默认值）
            // 毕业套默认：天顶剑(4956) + 神圣套(556/557/558)
            int weaponId = 4956, helmetId = 556, chestId = 557, legsId = 558;

            // 参数: --bots N  --sec N  --chat N秒  --walk 0/1  --attack 0/1  --mine 0/1  --weapon ID  --helmet ID  --chest ID  --legs ID  --server 名  --user 账号  --pass 密码
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--bots" && i + 1 < args.Length) botCount = int.Parse(args[i + 1]);
                if (args[i] == "--sec" && i + 1 < args.Length) keepAliveSec = int.Parse(args[i + 1]);
                if (args[i] == "--chat" && i + 1 < args.Length) chatIntervalSec = int.Parse(args[i + 1]);
                if (args[i] == "--user" && i + 1 < args.Length) user = args[i + 1];
                if (args[i] == "--pass" && i + 1 < args.Length) pass = args[i + 1];
                if (args[i] == "--walk" && i + 1 < args.Length) walk = args[i + 1] != "0";
                if (args[i] == "--attack" && i + 1 < args.Length) attack = args[i + 1] != "0";
                if (args[i] == "--mine" && i + 1 < args.Length) mine = args[i + 1] != "0";
                if (args[i] == "--minedir" && i + 1 < args.Length) { int.TryParse(args[i + 1], out mineDir); mineDir = Math.Clamp(mineDir, 0, 4); }
                if (args[i] == "--minedepth" && i + 1 < args.Length) { int.TryParse(args[i + 1], out mineDepth); mineDepth = Math.Clamp(mineDepth, 10, 500); }
                if (args[i] == "--scanrange" && i + 1 < args.Length) { int.TryParse(args[i + 1], out oreScanRange); oreScanRange = Math.Clamp(oreScanRange, 5, 100); }
                if (args[i] == "--lockore" && i + 1 < args.Length) lockOre = args[i + 1] != "0";
                if (args[i] == "--minesnake" && i + 1 < args.Length) snake = args[i + 1] != "0";
                if (args[i] == "--weapon" && i + 1 < args.Length) weaponId = int.Parse(args[i + 1]);
                if (args[i] == "--helmet" && i + 1 < args.Length) helmetId = int.Parse(args[i + 1]);
                if (args[i] == "--chest" && i + 1 < args.Length) chestId = int.Parse(args[i + 1]);
                if (args[i] == "--legs" && i + 1 < args.Length) legsId = int.Parse(args[i + 1]);
                if (args[i] == "--host" && i + 1 < args.Length) host = args[i + 1];
                if (args[i] == "--port" && i + 1 < args.Length) port = int.Parse(args[i + 1]);
                if (args[i] == "--name" && i + 1 < args.Length) name = args[i + 1];
                if (args[i] == "--server" && i + 1 < args.Length) serverName = args[i + 1];
            }

            // target.json 配置
            string cfgPath = Path.Combine(AppContext.BaseDirectory, "target.json");
            if (File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "target.json")))
                cfgPath = Path.Combine(Directory.GetCurrentDirectory(), "target.json");
            if (File.Exists(cfgPath) && botCount == 1 && args.Length == 0)
            {
                var json = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(cfgPath));
                if (json != null)
                {
                    if (json.TryGetValue("host", out var h)) host = h.ToString();
                    if (json.TryGetValue("port", out var p) && int.TryParse(p.ToString(), out var pv)) port = pv;
                    if (json.TryGetValue("name", out var n)) name = n.ToString();
                }
            }

            Console.WriteLine($"[压测] 目标 {host}:{port}  并发 {botCount} 个 Bot  存活 {keepAliveSec} 秒");

            // 并发启动 N 个 Bot（保留引用供 stdin 指挥）
            var bots = new List<Bot>();
            var botsLock = new object();
            var tasks = new List<Task<(string, bool)>>();
            for (int i = 0; i < botCount; i++)
            {
                string botName = botCount > 1 ? $"{name}_{i}" : name;
                int sec = keepAliveSec;
                tasks.Add(Task.Run(() =>
                {
                    Bot bot = null;
                    try
                    {
                        bot = new Bot(host, port, botName, chatIntervalSec, walk, attack, weaponId, helmetId, chestId, legsId, mine, 8, serverName, user, pass, mineDir, lockOre, snake);
                        bot._mineDepthLimit = mineDepth;      // 下挖深度（--minedepth，默认 80）
                        bot._oreScanRange = oreScanRange;     // 矿脉扫描范围（--scanrange，默认 20）
                        lock (botsLock) bots.Add(bot);
                        bool ok = bot.Join(sec);
                        return (botName, ok);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[{botName}] ❌ 异常: {ex.Message}");
                        return (botName, false);
                    }
                    finally
                    {
                        bot?.Close();
                    }
                }));
            }

            // ── stdin 命令监听（面板指挥通道）──
            // 格式: "ALL mine"（全局）/ "Bot_3 mine"（单体）/ "ALL follow lanu"
            Task.Run(() =>
            {
                string line;
                while ((line = Console.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (line.Length == 0) continue;
                    bool all = line.StartsWith("ALL ", StringComparison.OrdinalIgnoreCase);
                    string cmd = all ? line.Substring(4).Trim() : line;
                    string targetName = null;
                    if (!all)
                    {
                        int sp = line.IndexOf(' ');
                        if (sp > 0) { targetName = line.Substring(0, sp).Trim(); cmd = line.Substring(sp + 1).Trim(); }
                    }
                    List<Bot> snap;
                    lock (botsLock) snap = bots.ToList();
                    int hit = 0;
                    // QUIT 指令：只断开指定 bot（面板单 bot 停止），不杀进程
                    bool isQuit = cmd.Equals("quit", StringComparison.OrdinalIgnoreCase)
                               || cmd.Equals("exit", StringComparison.OrdinalIgnoreCase)
                               || cmd.Equals("断开", StringComparison.OrdinalIgnoreCase);
                    foreach (var b in snap)
                    {
                        if (all || b.Name == targetName)
                        {
                            if (isQuit) { b.RequestQuit(); }
                            else { try { b.ReceiveCommand(cmd); } catch { } }
                            hit++;
                        }
                    }
                    if (isQuit) Console.WriteLine($"[cmd] 已发送退出指令: {(all ? "全部" : targetName)}");
                    else if (all) Console.WriteLine($"[cmd] 已广播 {hit} 个机器人: {cmd}");
                    else if (hit == 0) Console.WriteLine($"[cmd] 未找到机器人: {targetName}");
                    else Console.WriteLine($"[cmd] 已指挥 {targetName}: {cmd}");
                }
            });

            Task.WaitAll(tasks.ToArray());

            int ok = tasks.Count(t => t.Result.Item2);
            Console.WriteLine($"\n========== 压测结果 ==========");
            Console.WriteLine($"总数: {tasks.Count}  进服成功: {ok}  失败: {tasks.Count - ok}");
            foreach (var t in tasks)
                Console.WriteLine($"  {t.Result.Item1}: {(t.Result.Item2 ? "✅ 进服成功" : "❌ 失败")}");
            Console.WriteLine($"==============================");
        }
    }
}
