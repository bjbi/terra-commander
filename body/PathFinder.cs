using System;
using System.Collections.Generic;

namespace TerrariaBot
{
    // A* 寻路（网格地图）
    // map: 0=未知, 1=可行走(空气), 2=阻挡(固体墙)
    // 支持 4 方向移动 + 高度差 1 的爬坡（成本略高）；高度差 >1 视为不可达
    // 优化：
    //   1) 局部窗口 ±80 格（避免 8400x2400 全图数组 ~340MB 分配）
    //   2) 二叉堆优先队列取最小 f（O(log n)），替代线性扫描 O(n) + RemoveAt O(n) 移位
    //      —— 修复走路/跟随卡顿（原来一次寻路可达 O(n^2) 百万次操作）
    static class PathFinder
    {
        public struct Node { public int X, Y; }

        // 二叉堆（最小堆，按 f 值排序）——A* 开放列表专用
        class MinHeap
        {
            int[] _f;    // 节点 f 值
            int[] _x, _y; // 节点坐标
            int _count;
            int[] _pos;  // 坐标 → 堆内索引（用于 O(1) 查重/更新），按 lh 步长编码
            int _stride;

            public int Count => _count;

            public MinHeap(int cap, int lw, int lh)
            {
                _f = new int[cap]; _x = new int[cap]; _y = new int[cap];
                _stride = lh;
                _pos = new int[lw * lh];
                Array.Fill(_pos, -1);
            }

            int Key(int x, int y) => x * _stride + y;

            public void Push(int x, int y, int f)
            {
                int idx = _count++;
                _f[idx] = f; _x[idx] = x; _y[idx] = y;
                _pos[Key(x, y)] = idx;
                SiftUp(idx);
            }

            // 若节点已在堆中且新 f 更小 → 更新；否则插入
            public void PushOrDecrease(int x, int y, int f)
            {
                int key = Key(x, y);
                int idx = _pos[key];
                if (idx < 0) { Push(x, y, f); return; }
                if (f < _f[idx]) { _f[idx] = f; SiftUp(idx); }
            }

            public (int X, int Y, int F) PopMin()
            {
                var top = (_x[0], _y[0], _f[0]);
                _count--;
                if (_count > 0)
                {
                    _f[0] = _f[_count]; _x[0] = _x[_count]; _y[0] = _y[_count];
                    _pos[Key(_x[0], _y[0])] = 0;
                }
                _pos[Key(top.Item1, top.Item2)] = -1;
                if (_count > 0) SiftDown(0);
                return top;
            }

            void SiftUp(int i)
            {
                while (i > 0)
                {
                    int p = (i - 1) / 2;
                    if (_f[i] >= _f[p]) break;
                    Swap(i, p); i = p;
                }
            }

            void SiftDown(int i)
            {
                while (true)
                {
                    int l = i * 2 + 1, r = i * 2 + 2, m = i;
                    if (l < _count && _f[l] < _f[m]) m = l;
                    if (r < _count && _f[r] < _f[m]) m = r;
                    if (m == i) break;
                    Swap(i, m); i = m;
                }
            }

            void Swap(int a, int b)
            {
                (_f[a], _f[b]) = (_f[b], _f[a]);
                (_x[a], _x[b]) = (_x[b], _x[a]);
                (_y[a], _y[b]) = (_y[b], _y[a]);
                _pos[Key(_x[a], _y[a])] = a;
                _pos[Key(_x[b], _y[b])] = b;
            }
        }

        public static List<Node> Find(byte[,] map, int sx, int sy, int tx, int ty, int maxNodes = 8000)
        {
            int w = map.GetLength(0), h = map.GetLength(1);
            if (sx < 0 || sy < 0 || sx >= w || sy >= h || tx < 0 || ty < 0 || tx >= w || ty >= h)
                return null;
            if (sx == tx && sy == ty) return new List<Node> { new Node { X = tx, Y = ty } };

            // 局部窗口：起点/终点 ±80 格
            const int M = 80;
            int x0 = Math.Max(0, Math.Min(sx, tx) - M);
            int y0 = Math.Max(0, Math.Min(sy, ty) - M);
            int x1 = Math.Min(w - 1, Math.Max(sx, tx) + M);
            int y1 = Math.Min(h - 1, Math.Max(sy, ty) + M);
            int lw = x1 - x0 + 1, lh = y1 - y0 + 1;
            int rsx = sx - x0, rsy = sy - y0, rtx = tx - x0, rty = ty - y0;

            var g = new int[lw, lh];
            var came = new (int X, int Y)[lw, lh];
            var closed = new bool[lw, lh];
            for (int i = 0; i < lw; i++)
                for (int j = 0; j < lh; j++) g[i, j] = int.MaxValue;
            g[rsx, rsy] = 0;

            var open = new MinHeap(lw * lh, lw, lh);
            open.Push(rsx, rsy, Manhattan(rsx, rsy, rtx, rty));
            int expanded = 0;

            int[] dx = { 1, -1, 0, 0 };

            while (open.Count > 0 && expanded < maxNodes)
            {
                var (cx, cy, cf) = open.PopMin();
                if (closed[cx, cy]) continue;
                closed[cx, cy] = true;
                expanded++;
                if (cx == rtx && cy == rty)
                    return Reconstruct(came, rsx, rsy, rtx, rty, x0, y0);

                for (int d = 0; d < 4; d++)
                {
                    int nx = cx + dx[d];
                    int ny = cy;
                    if (d == 2) { nx = cx; ny = cy + 1; }
                    else if (d == 3) { nx = cx; ny = cy - 1; }
                    if (nx < 0 || ny < 0 || nx >= lw || ny >= lh) continue;
                    if (closed[nx, ny]) continue;

                    byte v = map[x0 + nx, y0 + ny];
                    // 目标格必须可走（转全局坐标查地图）；0=未知按可走但加成本惩罚（见下）
                    if (v == 2) continue;
                    // ★ 头部空间：玩家盒 20x42px 约 3 格高（路径格=身体中心行，头顶在 ny-1）。
                    //   1 格矮洞（目标格空气、头顶实心）物理走不进去，必须拒绝，
                    //   否则 A* 规划出"寻路成功但走不动"的路径 → 卡住触发搭桥
                    if (ny - 1 >= 0 && map[x0 + nx, y0 + ny - 1] == 2) continue;
                    // 上跳（y 减小=向上 1 格）：目标必须空气，且跳起后头顶 ny-2 也需空气
                    if (ny < cy)
                    {
                        if (v != 1) continue;
                        if (ny - 2 >= 0 && map[x0 + nx, y0 + ny - 2] == 2) continue;
                    }

                    int cost = 10;
                    // 未知格(0)可走但成本惩罚（14），让 A* 优先走已知空气，降低穿未探索墙体的概率
                    if (v == 0) cost = 14;
                    // Terraria y 向下增大：下落（ny>cy）/平走成本 10；上跳（ny<cy）需跳起，成本 12
                    if (ny < cy) cost += 2;
                    int ng = g[cx, cy] + cost;
                    if (ng < g[nx, ny])
                    {
                        g[nx, ny] = ng;
                        came[nx, ny] = (cx, cy);
                        open.PushOrDecrease(nx, ny, ng + Manhattan(nx, ny, rtx, rty));
                    }
                }
            }
            return null; // 找不到路径
        }

        static List<Node> Reconstruct((int X, int Y)[,] came, int sx, int sy, int tx, int ty, int x0, int y0)
        {
            var path = new List<Node>();
            int x = tx, y = ty;
            // 循环防护：路径长度不可能超过窗口节点总数（原 5000 < 窗口最大 25600，长蛇路径会被截断）
            int maxGuard = came.GetLength(0) * came.GetLength(1);
            while (!(x == sx && y == sy) && path.Count < maxGuard)
            {
                path.Add(new Node { X = x0 + x, Y = y0 + y });
                var p = came[x, y];
                x = p.X; y = p.Y;
            }
            path.Add(new Node { X = x0 + sx, Y = y0 + sy });
            path.Reverse();
            return path;
        }

        static int Manhattan(int ax, int ay, int bx, int by)
            // ★ 启发式乘单位成本（10）：原 h≈格数而 g 为 10/12 每格，低估 10 倍 → A* 退化为近似 BFS，扩展量大。
            //   admissible：单步最小成本 10，h≤g 成立。
            => (Math.Abs(ax - bx) + Math.Abs(ay - by)) * 10;
    }
}
