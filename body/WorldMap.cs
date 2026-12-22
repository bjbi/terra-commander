using System;
using System.IO;
using System.IO.Compression;

namespace TerrariaBot
{
    // 世界地图：从 TileSection(10) 包缓存方块数据，供 A* 寻路
    // map: 0=未知, 1=可走(空气), 2=阻挡(固体)
    // 1.4.5 实测: payload 整个是 Deflate 压缩（反编译 mfwh_DecompressTileBlock 确认），
    // 解压后 = xStart(Int32) yStart(Int32) width(Int16) height(Int16) + tiles + chest/sign/tileentity
    // ★ 实例类而非 static：多 Bot（--bots N）并发时每个 Bot 持有独立地图，
    //   否则各线程互相 Init 覆盖共享数组 → 竞态/崩溃 + Bot A 挖掘污染 Bot B 寻路
    class WorldMap
    {
        public byte[,] Map;
        public ushort[,] TypeMap;   // tile 类型（树/矿/土...），挖矿选工具用
        public byte[,] CollFlags;   // 物理碰撞标志（服务器物理照抄用）
        //   bit0-2: 形态码 0=完整 1=半砖 2=DownRight 3=DownLeft 4=UpRight 5=UpLeft
        //   bit3:   solidTopActive = SolidTop[type] && frameY==0（平台/家具可站顶，官方 Collision.cs L1888）
        public int Width, Height;
        // ★ 服务器已加载区块标记（KillTile 生效前置——反编译 MessageBuffer.cs case17 实锤：
        //   TileSections[sec] 未标记 → KillTile 按 fail 处理 = 挖不掉）。
        //   垂直下挖能挖（目标格=脚下区块已加载）、右直挖卡死（面前格跨未加载区块）= 实锤证据。
        public bool[,] LoadedSec;

        public void Init(int w, int h)
        {
            Width = w; Height = h;
            Map = new byte[w, h];          // 默认 0 未知
            TypeMap = new ushort[w, h];    // 默认 0 未知
            CollFlags = new byte[w, h];    // 默认 0 完整方块
            LoadedSec = new bool[(w + 199) / 200 + 1, (h + 149) / 150 + 1];
        }

        // 目标格所在区块是否已加载（服务器已下发 TileSendSection 认可）
        public bool IsLoaded(int tx, int ty)
        {
            if (LoadedSec == null || tx < 0 || ty < 0) return false;
            int sx = tx / 200, sy = ty / 150;
            if (sx >= LoadedSec.GetLength(0) || sy >= LoadedSec.GetLength(1)) return false;
            return LoadedSec[sx, sy];
        }

        // 标记区块已加载（收到 TileSendSection(10) 解析成功后调用）
        public void MarkLoaded(int x0, int y0, int w, int h)
        {
            if (LoadedSec == null) return;
            int sx0 = x0 / 200, sy0 = y0 / 150;
            int sx1 = (x0 + w - 1) / 200, sy1 = (y0 + h - 1) / 150;
            for (int sx = sx0; sx <= sx1; sx++)
                for (int sy = sy0; sy <= sy1; sy++)
                    if (sx >= 0 && sy >= 0 && sx < LoadedSec.GetLength(0) && sy < LoadedSec.GetLength(1))
                        LoadedSec[sx, sy] = true;
        }

        public bool UpdateFromSection(byte[] payload)
        {
            try
            {
                if (Map == null) return false;   // 未 Init 防御（正常流程 Init 先于收包循环）
                byte[] data = DeflateDecompress(payload, 12 + 600 * 600 * 20 + 64);
                if (data == null)
                {
                    Console.WriteLine($"[Map] ⚠️ 区块解压超上限（疑似异常/恶意数据）");
                    return false;
                }
                if (data.Length < 12) return false;

                using var br = new BinaryReader(new MemoryStream(data));
                int x0 = br.ReadInt32();
                int y0 = br.ReadInt32();
                short w = br.ReadInt16();
                short h = br.ReadInt16();
                if (w <= 0 || h <= 0 || w > 600 || h > 600) return false;

                int remaining = data.Length - (int)br.BaseStream.Position;
                if (remaining < 1) return false;

                byte[] tiles = new byte[remaining];
                Array.Copy(data, 12, tiles, 0, remaining);

                if (!ParseTiles(tiles, w, h, x0, y0))
                {
                    Console.WriteLine($"[Map] ⚠️ 解析失败 x={x0} y={y0} w={w} h={h} 解压后={data.Length}");
                    return false;
                }
                MarkLoaded(x0, y0, w, h);   // ★ 服务器已下发该区块 → KillTile 会被接受
                Console.WriteLine($"[Map] ✅ 区块加载 x={x0} y={y0} w={w} h={h}");
                return true;
            }
            catch (Exception ex) { Console.WriteLine($"[Map] 异常: {ex.Message}"); return false; }
        }

        // 受限解压：超 maxOut 返回 null（防 zip bomb OOM——原 CopyTo 无上限，w/h 校验又在解压后，防不住）
        static byte[] DeflateDecompress(byte[] src, int maxOut)
        {
            using var ms = new MemoryStream(src);
            using var ds = new DeflateStream(ms, CompressionMode.Decompress);
            using var outMs = new MemoryStream();
            var buf = new byte[8192];
            int n;
            while ((n = ds.Read(buf, 0, buf.Length)) > 0)
            {
                if (outMs.Length + n > maxOut) return null;
                outMs.Write(buf, 0, n);
            }
            return outMs.ToArray();
        }

        // tile 格式（1.4.5 反编译权威，含 RLE 重复）:
        // b4: bit0=有b3, bit1=active, bit2=有wall, bit3-4=liquid类型, bit5=type为UInt16,
        //     bit6-7=RLE重复计数编码(0=无,1=后跟1字节,2/3=后跟Int16)
        // b3(仅b4&1): bit0=有b2, bit1=wire, bit2=wire2, bit3=wire3, bit4-6=slope
        // b2(仅b3&1): bit0=有b, bit1=actuator, bit2=inActive, bit3=tileColor,
        //     bit4=wallColor, bit5=wire4, bit6=wall高位扩展, bit7=shimmer
        // b(仅b2&1): bit1=invisibleBlock, bit2=invisibleWall, bit3=fullbrightBlock, bit4=fullbrightWall
        // active → type(byte/UInt16) + [frameX/frameY 若 frameImportant] + [color]
        // wall → wall(byte) + [wallColor] + [wall高位]
        // liquid → liquid(byte)
        // RLE: 读完后按 b4 高位读重复计数，后续 N 个 tile 复制当前
        bool ParseTiles(byte[] data, int w, int h, int x0, int y0)
        {
            int off = 0;
            int num = 0;            // RLE 剩余重复数
            byte lastMapVal = 1;    // 上一个 tile 的地图值（RLE 复制用）
            ushort lastTypeVal = 0; // 上一个 tile 的类型（RLE 复制用）
            byte lastCollFlags = 0; // 上一个 tile 的碰撞标志（RLE 复制用）
            for (int i = 0; i < w * h; i++)
            {
                int gx = x0 + (i % w);
                int gy = y0 + (i / w);
                if (num > 0)
                {
                    num--;
                    if (gx >= 0 && gy >= 0 && gx < Width && gy < Height)
                    {
                        Map[gx, gy] = lastMapVal;
                        TypeMap[gx, gy] = lastTypeVal;
                        CollFlags[gx, gy] = lastCollFlags;
                    }
                    continue;
                }

                if (off >= data.Length) return false;
                byte b4 = data[off++];
                byte b3 = 0, b2 = 0, b = 0;
                if ((b4 & 1) != 0)
                {
                    if (off >= data.Length) return false;
                    b3 = data[off++];
                    if ((b3 & 1) != 0)
                    {
                        if (off >= data.Length) return false;
                        b2 = data[off++];
                        if ((b2 & 1) != 0)
                        {
                            if (off >= data.Length) return false;
                            b = data[off++];
                        }
                    }
                }

                // ★ 服务器物理照抄：slope 编码在 b3 bits4-6（NetMessage mfwh_CompressTileBlock 已确证）：
                //   线上值 0=完整 1=半砖 2=DownRight 3=DownLeft 4=UpRight 5=UpLeft
                //   （半砖是独立编码值 1，不是 slope=5；内部 slope() 1-4 由 2-5 减 1 得到）
                int slopeCode = (b3 >> 4) & 7;
                bool active = (b4 & 2) != 0;
                ushort type = 0;
                short fY = 0;   // frameY（平台 solidTopActive 判定：SolidTop && frameY==0 才参与碰撞）
                if (active)
                {
                    if ((b4 & 0x20) != 0)
                    {
                        if (off + 2 > data.Length) return false;
                        type = (ushort)(data[off] | (data[off + 1] << 8));
                        off += 2;
                    }
                    else
                    {
                        if (off >= data.Length) return false;
                        type = data[off++];
                    }
                    if (type < TileTable.FrameImportant.Length && TileTable.FrameImportant[type])
                    {
                        if (off + 4 > data.Length)
                        {
                            // 带 type 的越界日志：frameImportant 表若缺新 tile，帧数据会被当标志位读 → 整块错位
                            Console.WriteLine($"[Map] ⚠️ 解析越界: tile={type} off={off}/{data.Length}（疑似 FrameImportant 表缺该 type）");
                            return false;
                        }
                        // ★ 服务器物理照抄：保留 frameY（平台碰撞语义 tileSolidTop && frameY==0 才参与，Collision.cs L1888）
                        fY = (short)(data[off + 2] | (data[off + 3] << 8));
                        off += 4; // frameX + frameY
                    }
                    if ((b2 & 8) != 0) { if (off >= data.Length) return false; off++; } // tile color
                }
                if ((b4 & 4) != 0) // wall
                {
                    if (off >= data.Length) return false;
                    off++;
                    if ((b2 & 0x10) != 0) { if (off >= data.Length) return false; off++; } // wall color
                    if ((b2 & 0x40) != 0) { if (off >= data.Length) return false; off++; } // wall 高位扩展
                }
                if (((b4 & 0x18) >> 3) != 0) // liquid
                {
                    if (off >= data.Length) return false;
                    off++;
                }

                // ★ 碰撞标志：bit0-2 形态码 + bit3 solidTopActive（平台/家具可站顶：SolidTop[type] && frameY==0）
                byte cf = (byte)slopeCode;
                bool sta = active && type < TileTable.SolidTop.Length && TileTable.SolidTop[type] && fY == 0;
                if (sta) cf |= 8;
                lastMapVal = active ? (TileTable.IsBlocking(type) ? (byte)2 : (byte)1) : (byte)1;
                lastTypeVal = active ? type : (ushort)0;
                lastCollFlags = cf;
                if (gx >= 0 && gy >= 0 && gx < Width && gy < Height)
                {
                    Map[gx, gy] = lastMapVal;
                    TypeMap[gx, gy] = lastTypeVal;
                    CollFlags[gx, gy] = cf;
                }

                // RLE 重复计数
                int enc = (b4 & 0xC0) >> 6;
                if (enc == 1)
                {
                    if (off >= data.Length) return false;
                    num = data[off++];
                }
                else if (enc >= 2)
                {
                    if (off + 2 > data.Length) return false;
                    num = data[off] | (data[off + 1] << 8);
                    off += 2;
                }
            }
            return true;
        }

        // ★ 服务器物理照抄：碰撞标志读取器
        // 是否可站顶（平台/家具：SolidTop && frameY==0，官方 Collision.cs L1888 语义）
        public bool IsSolidTop(int tx, int ty)
        {
            if (tx < 0 || ty < 0 || tx >= Width || ty >= Height || CollFlags == null) return false;
            return (CollFlags[tx, ty] & 8) != 0;
        }
        // 形态码：0=完整 1=半砖 2=DownRight 3=DownLeft 4=UpRight 5=UpLeft
        public byte GetSlopeCode(int tx, int ty)
        {
            if (tx < 0 || ty < 0 || tx >= Width || ty >= Height || CollFlags == null) return 0;
            return (byte)(CollFlags[tx, ty] & 7);
        }
    }
}
