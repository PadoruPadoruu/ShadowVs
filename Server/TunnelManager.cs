using System;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Shadowbus.Server.Network;

namespace Shadowbus.Server
{
    /// <summary>
    /// 管理联机虚拟网会话（EasyTier，两阶段动态种子方案）。
    ///
    ///  - 运行时位于游戏目录 `Shadowverse\EasyTier\easytier-core.exe`（便携版，无服务）；
    ///    会话日志在旁边 `EasyTier\OnlineLogs\`。旧包体布局（`<包体根>\EasyTier\`）仍兼容。
    ///  - 一次 UAC 启动一个隐藏 PowerShell 会话脚本：它拉起本机的 EasyTier
    ///    实例、完成客机的密钥领取，并在游戏退出后自动清理一切。
    ///    提权脚本启动后立即返回——插件在协程里轮询虚拟 IP，主线程不阻塞。
    ///
    /// 房主会话（StartHostSession）：
    ///   1. 防火墙：游戏端口只对 RFC1918 私网源放行 + 放行 easytier-core.exe；
    ///   2. 发现网 Shadowbus-Lobby-v1 实例（EasyTier DHCP 自分配 IP——无中心
    ///      分配方、冲突自动让开——监听 11020，-p 公共节点供跨网会面）；
    ///   3. 战斗网实例（10.126.200.1，网名=SBR+房号，密钥=每房 CSPRNG 随机）。
    ///
    /// 客机会话（StartGuestSession）：
    ///   1. 同样的防火墙步骤；
    ///   2. 发现网实例（DHCP，不监听，-p 公共节点）；
    ///   3. 并发扫描发现网/物理私网网段的游戏端口（纯 .NET TCP，线程安全），
    ///      向应答者 /sbjoin?id={房号} 领取本房随机密钥（限速端点）；
    ///   4. 战斗网实例直连应答者 IP 的 11010（同网/同局域网零公共节点依赖，
    ///      -p 公共节点兜底跨网打洞）。
    ///
    /// 关键规则：每个需要跨网会面的 EasyTier 实例都必须显式 -p 公共节点。
    /// </summary>
    internal static class TunnelManager
    {
        private const string FirewallRuleName = "ShadowbusOnline";
        // 实例名按角色区分：清理时只杀本角色的实例，同一台机器上
        // "一个游戏实例当房主 + 另一个当客机"可以共存。
        private const string InstanceName = "shadowbus";
        private const string InstanceNameLobby = "shadowbus-lobby";
        private const string GuestInstanceName = "shadowbus-guest";
        private const string GuestInstanceNameLobby = "shadowbus-guest-lobby";

        /// <summary>清理本角色的 EasyTier 实例（按命令行匹配，不误杀另一角色）。</summary>
        /// <summary>
        /// 本包 EasyTier 目录的实例集合：优先按可执行路径过滤；提权会话读不到
        /// Path（实测为 NULL）时退回按名字全取——专用包里的 easytier 只可能是
        /// 本包的，调用方必须先用「没有别的游戏实例在跑」的守卫约束。
        /// </summary>
        private static string OurInstancesPsExpr()
        {
            // $( ) 子表达式内允许多语句（圆括号 ( ) 只允许单个表达式，
            // 内部带分号会解析失败并拖死整个脚本——17:01 会话日志全空的根因）。
            return
                "$( " +
                "$pk=@(Get-Process easytier-core -ErrorAction SilentlyContinue); " +
                "$m=@($pk | Where-Object { $_.Path -eq '__CORE_EXE__' }); " +
                "if($pk.Count -gt 0 -and $m.Count -eq 0){ $m=$pk }; " +
                "$m )";
        }

        /// <summary>
        /// 清理本包 EasyTier 残留（脚本开头用）：优先按角色命令行匹配（不误杀
        /// 同机另一角色的实例）；实测提权会话里 CIM 枚举可能静默失效（matched=0
        /// 但进程在），所以补一个路径兜底——仅当没有「本进程之外的游戏实例」
        /// 在跑时才按可执行路径全清（有别的游戏在跑就绝不动别人的实例）。
        /// </summary>
        private static string CleanupLines(string instanceName, string instanceNameLobby, int ownPid)
        {
            return
                "$stale=@(Get-CimInstance -Query 'SELECT * FROM Win32_Process WHERE Name = ''easytier-core.exe''' | " +
                "Where-Object { $_.CommandLine -match '--instance-name\\s+(" + instanceName + "|" + instanceNameLobby + ")( |$)' });" +
                "foreach($p in $stale){ Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue };" +
                "$others=@(Get-Process Shadowverse -ErrorAction SilentlyContinue | Where-Object { $_.Id -ne " + ownPid + " });" +
                "if($others.Count -eq 0){" +
                OurInstancesPsExpr() + " | Stop-Process -Force -ErrorAction SilentlyContinue };" +
                "W ('stale cleanup: role-matched=' + $stale.Count + ', remaining easytier=' + " +
                "@(Get-Process easytier-core -ErrorAction SilentlyContinue).Count);";
        }

        /// <summary>
        /// 会话开始时的残留实例清理（按记录的 PID，2026-10-05）。
        ///
        /// EasyTier 实例只在游戏退出时才被杀——同一局游戏里「先建房再以客机加入」
        /// 或「关房重开」时它们还活着：旧战斗网适配器占着战斗网 IP，新会话的连接会被
        /// 路由到死网络（实测：领取规则「目标计算机积极拒绝」、客人永远进不了房）。
        ///
        /// 提权上下文里 CIM / Get-Process 的命令行与路径枚举会静默失效（实测把 2 个
        /// 活实例报成 0），唯一可靠的标识是我们自己写进会话日志的 PID
        /// （"instance started pid=N"）。这里在普通权限下解析日志、核实该 PID 现在确实
        /// 是 easytier-core，再把清单交给提权脚本按 PID 直杀（同为管理员，杀得动）。
        /// 同机双开（检测到第二个 Shadowverse 进程）时返回空——避免误杀另一局的实例。
        /// </summary>
        private static string StaleKillLines()
        {
            try
            {
                if (System.Diagnostics.Process.GetProcessesByName("Shadowverse").Length > 1)
                {
                    return string.Empty;
                }

                var running = new System.Collections.Generic.HashSet<int>();
                foreach (var process in System.Diagnostics.Process.GetProcessesByName("easytier-core"))
                {
                    running.Add(process.Id);
                }

                if (running.Count == 0 || !System.IO.Directory.Exists(SessionLogDirectory))
                {
                    return string.Empty;
                }

                var pids = new System.Collections.Generic.List<int>();
                var regex = new System.Text.RegularExpressions.Regex(@"instance started .*pid=(\d+)");
                foreach (string log in System.IO.Directory.GetFiles(SessionLogDirectory, "tunnel-*.log"))
                {
                    string text = null;
                    try
                    {
                        // 只信近 3 天的日志：太老的 PID 即便被系统复用成别的 easytier，
                        // 也不是"上一场"的实例，不应纳入清理清单。
                        if (System.IO.File.GetLastWriteTimeUtc(log) < DateTime.UtcNow.AddDays(-3))
                            continue;
                        // FileShare.ReadWrite：会话日志可能正被提权脚本追加（旧实现的
                        // File.ReadAllText 是 FileShare.Read，会挡掉脚本那次写入）。
                        using (var stream = new System.IO.FileStream(
                            log,
                            System.IO.FileMode.Open,
                            System.IO.FileAccess.Read,
                            System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
                        using (var reader = new System.IO.StreamReader(stream))
                            text = reader.ReadToEnd();
                    }
                    catch
                    {
                        continue;
                    }

                    if (text == null)
                        continue;

                    foreach (System.Text.RegularExpressions.Match match in regex.Matches(text))
                    {
                        if (int.TryParse(match.Groups[1].Value, out int pid) &&
                            running.Contains(pid) && !pids.Contains(pid))
                        {
                            pids.Add(pid);
                        }
                    }
                }

                if (pids.Count == 0)
                {
                    return string.Empty;
                }

                Plugin.Logger.LogInfo(
                    "[Tunnel] 检测到上一场残留的 EasyTier 实例 " + pids.Count +
                    " 个（PID: " + string.Join(",", pids) + "），提权脚本将按 PID 清理。");
                return
                    "$stalePids=@(" + string.Join(",", pids) + ");" +
                    "foreach($p in $stalePids){ Stop-Process -Id $p -Force -ErrorAction SilentlyContinue };" +
                    "Start-Sleep -Milliseconds 300;" +
                    "W ('stale pids killed: ' + $stalePids.Count);";
            }
            catch (Exception exception)
            {
                Plugin.Logger?.LogDebug("[Tunnel] 残留实例清点失败：" + exception.Message);
                return string.Empty;
            }
        }
        private const string LobbyNetworkName = "Shadowbus-Lobby-v1";
        private const int LobbyListenerPort = 11020;

        /// <summary>
        /// 内置节点池（全部为社区公益共享节点，best-effort；数据由 network-secret
        /// 端到端加密）。来源：ruixuan.online 社区监控面板（在线率/延迟实证）+
        /// GitHub EasyTier Public Relay。会随动态刷新（PreferredPeers）自动让位给
        /// 更优节点；Mods/Online/peers.txt 永远排在最前（用户配置最高优先）。
        /// </summary>
        internal static readonly string[] BuiltinPeers =
        {
            // 锚点（第一项）= 双方 -p 列表的公共首项，必须是协议级存活节点
            //（2026-10-07 两轮真握手实测；GitHub 本机 TUN 下未验证，保留尾部）。
            "tcp://easytier.weiai.org.cn:11010", // 厦门电信（锚点，握手 OK×2）
            "tcp://183.230.36.171:11010",        // 重庆移动裸 IP（握手 OK×2）
            "wss://et.chinokou.cn",              // EdgeOne CDN（握手 OK×2）
            "tcp://225284.xyz:11010",            // 上海电信（复测 OK）
            "udp://et.basd1.de:11010",           // 枣庄 BGP（复测 OK）
            "wss://et.xn--6kr850c.com",          // et.南梁.com（punycode，握手 OK）
            "tcp://161.33.207.13:11010",         // GitHub（本机 TUN 下未验证，保留）
            "udp://161.33.207.13:11010",
        };

        /// <summary>
        /// 动态刷新出来的优选节点（OnlineRuntime 从社区监控面板拉取，按延迟排序）；
        /// 空则全用内置池。
        /// </summary>
        internal static System.Collections.Generic.List<string> PreferredPeers { get; set; }

        /// <summary>
        /// 末位节点号 → 会合节点。房间码第 6 位（0-9）直接编码双方共用的会合点：
        /// 0=GitHub 海外（用户指定），1-9=当前全部实测存活节点按质量排布
        ///（2026-10-05 全员实测连通；面板 24h 在线率除注明外均为 100%）。
        /// </summary>
        internal static readonly string[] NodeSlots =
        {
            // 2026-10-07 两轮真握手实测（注意：本机开着 TUN 代理，早期一批「握手失败」
            // 复测大都活了——可能是代理或节点瞬时抖动；只有 GitHub 始终连不上）。
            // 8 个存活节点各占一个槽位，0 号按用户要求保留 GitHub。
            "tcp://161.33.207.13:11010",         // 0：GitHub 公益中继（用户指定保留；本机 TUN 下 5 次握手全败、未验证可用；相遇有锚点等公共活节点兜底）
            "tcp://easytier.weiai.org.cn:11010", // 1：厦门电信（锚点，握手 OK×2）
            "tcp://183.230.36.171:11010",        // 2：重庆移动裸 IP（握手 OK×2）
            "wss://et.chinokou.cn",              // 3：EdgeOne CDN（握手 OK×2）
            "tcp://225284.xyz:11010",            // 4：上海电信（首轮失败复测 OK）
            "udp://et.basd1.de:11010",           // 5：枣庄 BGP（首轮失败复测 OK）
            "tcp://us01.225284.xyz:11010",       // 6：美国入口 TCP（首轮失败复测 OK）
            "udp://us01.225284.xyz:11010",       // 7：美国入口 UDP（首轮失败复测 OK）
            "wss://et.xn--6kr850c.com",          // 8：et.南梁.com（punycode，握手 OK）
            "tcp://easytier.weiai.org.cn:11010", // 9：= 锚点（收尾）
        };

        /// <summary>节点 URL → 末位节点号（0-9）；不在表内返回 -1。</summary>
        internal static int SlotOf(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return -1;
            for (int i = 0; i < NodeSlots.Length; i++)
                if (string.Equals(NodeSlots[i], url, StringComparison.OrdinalIgnoreCase))
                    return i;
            return -1;
        }

        /// <summary>
        /// 本局房间选定的主会合节点（房主建房时按当时最优写入；空=未定，用锚点）。
        /// </summary>
        internal static string SessionPrimaryPeer { get; set; }

        /// <summary>
        /// 本会话实际使用的 -p 节点列表：**本局主会合节点（房间码末位）恒排第一**——
        /// EasyTier 共享节点互不串门，双方 -p 列表若无交集就永远遇不到；主节点
        /// 编码在共享房号末位里，双方天然一致。之后是动态优选 → 其余内置，去重，
        /// 最多 4 条。用户的 peers.txt 另行追加在前（ExtraPeersPsArgs）。
        /// </summary>
        internal static System.Collections.Generic.List<string> ResolvePeers()
        {
            string primary = string.IsNullOrEmpty(SessionPrimaryPeer)
                ? BuiltinPeers[0]
                : SessionPrimaryPeer;
            var result = new System.Collections.Generic.List<string> { primary };
            if (PreferredPeers != null)
            {
                foreach (string peer in PreferredPeers)
                {
                    if (!string.IsNullOrWhiteSpace(peer) && !result.Contains(peer))
                        result.Add(peer);
                    if (result.Count >= 4)
                        return result;
                }
            }
            foreach (string peer in BuiltinPeers)
            {
                if (!result.Contains(peer))
                    result.Add(peer);
                if (result.Count >= 4)
                    break;
            }
            return result;
        }

        /// <summary>
        /// 节点 URL 安全校验。节点串会被嵌进**提权 PowerShell 的命令行**（'-p','url'），
        /// 而来源既有远程监控面板，也有玩家粘贴的合成码——串里只要出现一个单引号
        /// 就能打破 PS 字符串字面量、向管理员会话注入任意命令。这里只放行
        /// 协议头 + 域名/IPv4/[IPv6] + 可选端口的形态，其余一律拒绝。
        /// </summary>
        internal static bool IsSafeNodeUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || url.Length > 200)
                return false;
            int schemeEnd = url.IndexOf("://");
            if (schemeEnd <= 0)
                return false;
            string scheme = url.Substring(0, schemeEnd).ToLowerInvariant();
            if (scheme != "tcp" && scheme != "udp" && scheme != "ws" && scheme != "wss")
                return false;
            foreach (char c in url.Substring(schemeEnd))
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') ||
                          c == '.' || c == '-' || c == ':' || c == '[' || c == ']' || c == '/';
                if (!ok)
                    return false;
            }
            return true;
        }

        /// <summary>把给定节点列表转成 PS 的 '-p','url' 参数串（最多 max 条）。
        /// 不安全的节点在这里被最终拦截（所有 -p 参数都经过本方法）。</summary>
        private static string PeersPsArgsFrom(
            System.Collections.Generic.IEnumerable<string> peers, int max)
        {
            var sb = new System.Text.StringBuilder();
            int n = 0;
            foreach (string peer in peers)
            {
                if (n >= max)
                    break;
                if (!IsSafeNodeUrl(peer))
                {
                    Plugin.Logger?.LogWarning("[Tunnel] 忽略不安全的节点串：" + peer);
                    continue;
                }
                sb.Append(",'-p','").Append(peer).Append("'");
                n++;
            }
            return sb.ToString();
        }

        private static string PeersPsArgs(int max)
        {
            return PeersPsArgsFrom(ResolvePeers(), max);
        }

        /// <summary>
        /// 客机侧 -p 列表：房主合成码携带的节点（=房主实际所在的会合点）优先，
        /// 自己解析的列表补位，去重，最多 4 条。
        /// </summary>
        private static System.Collections.Generic.List<string> ResolveGuestPeers(
            System.Collections.Generic.IEnumerable<string> hostPeers)
        {
            var result = new System.Collections.Generic.List<string>();
            if (hostPeers != null)
            {
                foreach (string peer in hostPeers)
                {
                    if (!string.IsNullOrWhiteSpace(peer) && !result.Contains(peer))
                        result.Add(peer);
                }
            }
            foreach (string peer in ResolvePeers())
            {
                if (!result.Contains(peer))
                    result.Add(peer);
                if (result.Count >= 4)
                    break;
            }
            return result;
        }

        /// <summary>
        /// 会合节点可达性探测（脚本开头跑）：对解析出的前两个节点做 TCP 探测，
        /// 结果逐条写会话日志；全部不可达时打醒目 WARN——同局域网直连与
        /// IPv6 直连不受影响。
        /// </summary>
        /// <summary>
        /// 真握手探测（插在实例启动之后执行，与其自举重叠、不额外拖慢会话）：
        /// TCP 探测只能证明端口开着（2026-10-07 实测：半数内置节点端口开、协议死，
        /// 握手时被对端直接关闭），所以用 easytier-core 对首节点（=本局的会合点）
        /// 建一次一次性网络，6 秒内日志出现 new peer connection added 才算真活。
        /// 结果写会话日志（REAL-OK / REAL-DEAD），给排障与节点维护提供事实。
        /// </summary>
        private static string RealNodeProbeLines()
        {
            var peers = ResolvePeers();
            if (peers.Count == 0)
            {
                return string.Empty;
            }

            return
                "$primaryPeer='" + peers[0] + "';" +
                "$po=$env:TEMP+'\\sb_probe_out.txt'; $pe=$env:TEMP+'\\sb_probe_err.txt';" +
                "try{ " +
                "$pr=Start-Process -FilePath '__CORE_EXE__' -ArgumentList @('--network-name',('SBPROBE'+(Get-Random -Minimum 100000 -Maximum 999999)),'--network-secret','probe','-p',$primaryPeer,'--instance-name','sb-probe','--no-listener') -WindowStyle Hidden -PassThru -RedirectStandardOutput $po -RedirectStandardError $pe; " +
                "$ok=$false; $dl=(Get-Date).AddSeconds(6); " +
                "while((Get-Date) -lt $dl -and -not $pr.HasExited){ Start-Sleep -Milliseconds 500; " +
                "if((Test-Path $po) -and (Select-String -Path $po -Pattern 'new peer connection added' -Quiet)){ $ok=$true; break } }; " +
                "if(-not $pr.HasExited){ Stop-Process -Id $pr.Id -Force -ErrorAction SilentlyContinue }; " +
                "if($ok){ W ('node '+$primaryPeer+' REAL-OK (easytier handshake verified)') } else { W ('node '+$primaryPeer+' REAL-DEAD (tcp up but handshake failed - rendezvous here will NOT work)') } " +
                "}catch{ W ('node probe error: '+$_.Exception.Message) };";
        }

        private static string PublicNodeProbeLines()
        {
            var peers = ResolvePeers();
            var literals = new System.Text.StringBuilder();
            for (int i = 0; i < peers.Count && i < 2; i++)
            {
                if (i > 0)
                    literals.Append(',');
                literals.Append('\'').Append(peers[i]).Append('\'');
            }
            return
                "$pnodeOk=0;" +
                "foreach($p in @(" + literals + ")){" +
                "$hp=$p; $i=$hp.LastIndexOf('://'); if($i -ge 0){ $hp=$hp.Substring($i+3) };" +
                // 无端口的 wss:// 域名按 443 探（[int]$null 会变 0 → 必 UNREACHABLE）。
                "$pp=$hp.Split(':'); $h=$pp[0]; $pt=443; if($pp.Length -gt 1){ $pt=[int]$pp[1] };" +
                "try{ $c=New-Object System.Net.Sockets.TcpClient; " +
                "$ar=$c.BeginConnect($h,$pt,$null,$null); " +
                "if($ar.AsyncWaitHandle.WaitOne(3000) -and $c.Connected){ $pnodeOk++; W ('node '+$p+' tcp-reachable') } " +
                "else { W ('node '+$p+' UNREACHABLE') }; $c.Close() }catch{ W ('node '+$p+' UNREACHABLE (dns/tcp)') } };" +
                "if($pnodeOk -eq 0){ W 'WARN: no rendezvous node reachable - cross-network discovery will NOT work; same-LAN direct connect still works. Setup a node in Mods/Online/peers.txt for cross-net play.' };";
        }

        private static string[] _extraPeers;
        private static bool _extraPeersLoaded;

        /// <summary>
        /// 自建共享节点支持：Mods/Online/peers.txt 每行一条 URL（tcp/udp/ws/wss/wg），
        /// 最多 4 条，追加到所有 EasyTier 实例的 -p 列表。公共节点被墙/关停时
        /// 自建节点即可无缝接管，无需改代码。
        /// </summary>
        private static string ExtraPeersPsArgs()
        {
            if (!_extraPeersLoaded)
            {
                _extraPeersLoaded = true;
                try
                {
                    string path = System.IO.Path.Combine(
                        BepInEx.Paths.GameRootPath, "Mods", "Online", "peers.txt");
                    if (System.IO.File.Exists(path))
                    {
                        var peers = new System.Collections.Generic.List<string>();
                        foreach (string line in System.IO.File.ReadAllLines(path))
                        {
                            string url = line.Trim();
                            if (url.Length == 0 || url.StartsWith("#", StringComparison.Ordinal))
                                continue;
                            // 白名单收口：peers.txt 是唯一从文件直插提权命令行的输入，
                            // 统一走 IsSafeNodeUrl（协议+域名/IP+端口），带单引号或
                            // 附加参数的内容在这里就被拒掉（wg:// 不在白名单内）。
                            if (IsSafeNodeUrl(url))
                            {
                                peers.Add(url);
                            }
                            else
                            {
                                Plugin.Logger.LogWarning(
                                    $"[Tunnel] peers.txt 节点未通过白名单校验，已跳过: {url}");
                            }
                            if (peers.Count >= 4)
                                break;
                        }
                        _extraPeers = peers.ToArray();
                        if (_extraPeers.Length > 0)
                            Plugin.Logger.LogInfo(
                                $"[Tunnel] 已加载 {_extraPeers.Length} 条自建节点（Mods/Online/peers.txt）");
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogWarning($"[Tunnel] 读取 peers.txt 失败: {ex.Message}");
                }
            }

            if (_extraPeers == null || _extraPeers.Length == 0)
                return string.Empty;
            var args = new System.Text.StringBuilder();
            foreach (string peer in _extraPeers)
                args.Append(",'-p','").Append(peer).Append("'");
            return args.ToString();
        }

        /// <summary>定位 easytier-core.exe；找不到返回 null。</summary>
        public static string ResolveCoreExe()
        {
            string gameRoot = BepInEx.Paths.GameRootPath;
            if (string.IsNullOrEmpty(gameRoot))
                return null;

            // 2026-10-17 起的布局：EasyTier\ 收进游戏目录（Shadowverse\EasyTier\），
            // 和联机会话日志（EasyTier\OnlineLogs\）放在一起，包体根只剩游戏与 Resources。
            string coreExe = System.IO.Path.Combine(gameRoot, "EasyTier", "easytier-core.exe");
            if (System.IO.File.Exists(coreExe))
                return coreExe;

            // 旧布局兼容：EasyTier\ 在包体根（= 游戏目录的上一级）。老包不用重排也能用。
            string packageRoot = System.IO.Path.GetFullPath(
                System.IO.Path.Combine(gameRoot, ".."));
            string legacy = System.IO.Path.Combine(packageRoot, "EasyTier", "easytier-core.exe");
            return System.IO.File.Exists(legacy) ? legacy : null;
        }

        /// <summary>
        /// 枚举本机的全球 IPv6 地址（2xxx-3xxx，排除链路本地/回环/临时隐私地址），
        /// 最多 4 个。IPv6 直连方案的房主侧探测：路由器开 IPv6 后，房主把这些
        /// 地址随「房号@地址」发给朋友，客机直接 -p 连接，无需任何会合节点。
        /// </summary>
        public static System.Collections.Generic.List<string> ProbeGlobalIpv6Addresses()
        {
            var result = new System.Collections.Generic.List<string>();
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.OperationalStatus != OperationalStatus.Up)
                        continue;
                    IPInterfaceProperties properties = nic.GetIPProperties();
                    if (properties == null)
                        continue;
                    foreach (UnicastIPAddressInformation info in properties.UnicastAddresses)
                    {
                        if (info.Address == null ||
                            info.Address.AddressFamily != AddressFamily.InterNetworkV6)
                            continue;
                        string ip = info.Address.ToString();
                        if (ip.StartsWith("fe80", StringComparison.OrdinalIgnoreCase) ||
                            ip.StartsWith("fd", StringComparison.OrdinalIgnoreCase) ||
                            ip == "::1")
                            continue;
                        // 剔除隐私扩展的随机临时地址（SuffixOrigin=Random），只留稳定地址。
                        bool placeholder = false;
                        try
                        {
                            placeholder = info.SuffixOrigin ==
                                System.Net.NetworkInformation.SuffixOrigin.Random;
                        }
                        catch
                        {
                            placeholder = false;
                        }
                        if (placeholder)
                            continue;
                        if (!result.Contains(ip))
                            result.Add(ip);
                        if (result.Count >= 4)
                            return result;
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogDebug("[Tunnel] IPv6 probe 失败：" + ex.Message);
            }
            return result;
        }

        /// <summary>
        /// 房主会话：启动提权脚本（立即返回，不阻塞主线程）。战斗网虚拟 IP
        /// 出现后房间即可被加入，用 IsVirtualIpPresent/WaitVirtualIp 观察。
        /// </summary>
        public static bool StartHostSession(string networkName, string networkSecret, int gamePort, out string error)
        {
            return StartScript(BuildHostSessionScript(networkName, networkSecret, gamePort), "房主", out error);
        }

        /// <summary>
        /// 客机会话：启动提权脚本（立即返回）。脚本内完成：进发现网 → 扫描 →
        /// 领取密钥 → 进战斗网。战斗网 IP（GuestVirtualIp）出现即代表全部就绪。
        /// <paramref name="directEndpoints"/>：房主的 IPv6 直连地址（含方括号形式）；
        /// <paramref name="hostPeers"/>：房主合成码携带的会合节点清单（保证与房主
        /// 同一相遇点）。非空时客机脚本优先使用，失败再落自己的解析列表兜底。
        /// </summary>
        public static bool StartGuestSession(
            string roomId, int gamePort,
            System.Collections.Generic.IEnumerable<string> directEndpoints,
            System.Collections.Generic.IEnumerable<string> hostPeers,
            out string error)
        {
            return StartScript(
                BuildGuestSessionScript(roomId, gamePort, directEndpoints, hostPeers), "客机", out error);
        }

        public static bool IsVirtualIpPresent(string virtualIp)
        {
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;
                    IPInterfaceProperties properties = nic.GetIPProperties();
                    if (properties == null)
                        continue;
                    foreach (UnicastIPAddressInformation info in properties.UnicastAddresses)
                    {
                        if (string.Equals(info.Address.ToString(), virtualIp, StringComparison.Ordinal) &&
                            info.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning($"[Tunnel] 枚举网卡失败: {ex.Message}");
            }
            return false;
        }

        /// <summary>提权脚本的会话日志目录（EasyTier\OnlineLogs，随包体可写）。</summary>
        public static string SessionLogDirectory
        {
            get
            {
                string gameRoot = BepInEx.Paths.GameRootPath;
                if (!string.IsNullOrEmpty(gameRoot))
                {
                    // 新布局：游戏目录\EasyTier\OnlineLogs（EasyTier\ 存在就认定是新布局）。
                    string easyTierInGame = System.IO.Path.Combine(gameRoot, "EasyTier");
                    if (System.IO.Directory.Exists(easyTierInGame))
                        return System.IO.Path.Combine(easyTierInGame, "OnlineLogs");

                    // 旧布局：<包体根>\EasyTier\ + <包体根>\Resources\OnlineLogs。
                    string packageRoot = System.IO.Path.GetFullPath(
                        System.IO.Path.Combine(gameRoot, ".."));
                    string legacyEasyTier = System.IO.Path.Combine(packageRoot, "EasyTier");
                    if (System.IO.Directory.Exists(legacyEasyTier))
                        return System.IO.Path.Combine(legacyEasyTier, "OnlineLogs");
                    return System.IO.Path.Combine(packageRoot, "Resources", "OnlineLogs");
                }
                return System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ShadowbusOnlineLogs");
            }
        }

        private static string _currentSessionLogPath;

        private static int _nextFailurePollAt;

        private static int _nextBattleStartPollAt;

        private static bool _sessionBattleStarted;

        private static int _nextLobbyIpPollAt;

        private static string _sessionHostLobbyIp;

        /// <summary>
        /// 从会话日志解析客机实际领到凭证的发现网 IP（行：credential received from X）。
        /// 战斗网会合慢时，规则领取/WebSocket 可退回这条已验证可用的路径。
        /// </summary>
        public static string SessionHostLobbyIp()
        {
            if (!string.IsNullOrEmpty(_sessionHostLobbyIp) || string.IsNullOrEmpty(_currentSessionLogPath))
            {
                return _sessionHostLobbyIp;
            }

            try
            {
                if (Environment.TickCount < _nextLobbyIpPollAt)
                {
                    return null;
                }

                _nextLobbyIpPollAt = Environment.TickCount + 1000;
                if (!System.IO.File.Exists(_currentSessionLogPath))
                {
                    return null;
                }

                // 同样用 FileShare.ReadWrite：这一步只是解析「credential received from X」，
                // 若用默认共享模式会把脚本正在写的那一行挡回去（丢失发现网兜底地址）。
                foreach (string line in ReadSessionLogLines(_currentSessionLogPath))
                {
                    int marker = line.IndexOf("credential received from ", StringComparison.Ordinal);
                    if (marker < 0)
                        continue;
                    string ip = line.Substring(marker + "credential received from ".Length).Trim();
                    if (ip.Length > 0)
                    {
                        _sessionHostLobbyIp = ip;
                        break;
                    }
                }
            }
            catch
            {
                // 日志读取失败按"尚未拿到"处理，下一秒重试。
            }
            return _sessionHostLobbyIp;
        }

        /// <summary>
        /// 读会话日志的全部行。**必须**用 <c>FileShare.ReadWrite</c>：默认的
        /// <c>File.ReadAllLines</c> / <c>new StreamReader(path)</c> 是
        /// <c>FileShare.Read</c>，会**拒绝并发写入**；而游戏侧每秒轮询这个文件、
        /// 提权脚本正往里追加 —— 只用 FileShare.Read 打开会让脚本那一次
        /// <c>Add-Content</c> 直接抛 IOException 并被脚本静默吞掉，关键行永久丢失。
        /// 2026-10-16 21:06 局「加入房间卡死」就是这么来的（见 W/M 注释）。
        /// </summary>
        private static string[] ReadSessionLogLines(string path)
        {
            using (var stream = new System.IO.FileStream(
                path,
                System.IO.FileMode.Open,
                System.IO.FileAccess.Read,
                System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
            using (var reader = new System.IO.StreamReader(stream))
            {
                var lines = new System.Collections.Generic.List<string>();
                string line;
                while ((line = reader.ReadLine()) != null)
                    lines.Add(line);
                return lines.ToArray();
            }
        }

        /// <summary>
        /// 会话日志里「战斗网已经在推进」的行。任一条命中都说明**本会话**的战斗
        /// 实例已拉起（会话日志是按会话新建的，无需再区分新旧）：
        ///   <c>battle instance started …</c>  脚本自己写的启动行（旧实现只看这一条）
        ///   <c>battle(host)</c> / <c>battle(guest@</c>  实例起来后 +8s/+33s 打的 peer/route 表
        ///   <c>LINK=…</c>                      链路判定行
        /// 只认第一条时，只要那一次写盘失败就整局卡死（2026-10-16 21:06 局实测）。
        /// </summary>
        private static bool IsBattleProgressLine(string line)
        {
            if (string.IsNullOrEmpty(line))
                return false;
            return line.IndexOf("battle instance started", StringComparison.Ordinal) >= 0 ||
                   line.IndexOf("battle(host)", StringComparison.Ordinal) >= 0 ||
                   line.IndexOf("battle(guest@", StringComparison.Ordinal) >= 0 ||
                   line.IndexOf("LINK=", StringComparison.Ordinal) >= 0;
        }

        /// <summary>
        /// 当前会话的提权脚本是否已经把战斗网实例拉起来了。
        /// 客机就绪判定必须同时满足「本会话已开战斗网」与「GuestVirtualIp 在位」：
        /// 单独看 IP 在位会把**上一场残留的适配器**（同局换角色/重试时还活着）当成
        /// 新会话就绪，随后领规则、连 SocketIO 全部打进死网络（实测表现：重试必失败，
        /// 重启游戏才能恢复）。
        /// ⚠️ 2026-10-16：判据不再只看日志里那一条启动行——脚本侧写盘可能被读句柄
        /// 拒绝而静默丢行（见 ReadSessionLogLines 注释），改为：
        ///   ① sidecar 文件 <c>&lt;会话日志&gt;.mark</c> 存在（脚本用 M 写，无人读取，免疫竞态）；
        ///   ② 会话日志里出现任意一条战斗网推进行（IsBattleProgressLine）。
        /// </summary>
        public static bool SessionBattleStarted()
        {
            if (_sessionBattleStarted || string.IsNullOrEmpty(_currentSessionLogPath))
            {
                return _sessionBattleStarted;
            }

            try
            {
                // ① 无人读取的 sidecar：与「游戏侧读句柄」的竞态完全无关。
                if (System.IO.File.Exists(_currentSessionLogPath + ".mark"))
                {
                    _sessionBattleStarted = true;
                    return true;
                }

                if (Environment.TickCount < _nextBattleStartPollAt)
                {
                    return false;
                }

                _nextBattleStartPollAt = Environment.TickCount + 1000;
                if (!System.IO.File.Exists(_currentSessionLogPath))
                {
                    return false;
                }

                // ② 会话日志里的任意战斗网推进行。
                foreach (string line in ReadSessionLogLines(_currentSessionLogPath))
                {
                    if (IsBattleProgressLine(line))
                    {
                        _sessionBattleStarted = true;
                        break;
                    }
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger?.LogDebug("[Tunnel] 会话日志轮询失败：" + exception.Message);
            }

            return _sessionBattleStarted;
        }

        /// <summary>
        /// 轮询当前会话日志里的失败标记（节流到每秒一次；协程等待虚拟网时调用）。
        /// 提权脚本放弃时会写 <c>FAILED: …</c>（如 8 轮扫描无人应答、凭证网名不符）
        /// 或 <c>FATAL: …</c>（实例启动失败）——此时不必等满协程的超时，可以立刻
        /// 把真实原因报给玩家。返回失败原文，没有失败则返回 null。
        /// </summary>
        public static string PollSessionFailure()
        {
            if (string.IsNullOrEmpty(_currentSessionLogPath))
            {
                return null;
            }

            try
            {
                if (Environment.TickCount < _nextFailurePollAt)
                {
                    return null;
                }

                _nextFailurePollAt = Environment.TickCount + 1000;
                if (!System.IO.File.Exists(_currentSessionLogPath))
                {
                    return null;
                }

                // 会话日志用 FileShare.ReadWrite 读（见 ReadSessionLogLines 注释）：
                // 默认共享模式会拒绝脚本侧的并发追加，导致 FAILED:/FATAL: 行被静默丢掉，
                // 提权脚本明明已经放弃、协程却傻等满 180 秒。
                foreach (string line in ReadSessionLogLines(_currentSessionLogPath))
                {
                    if (line.Contains("FAILED:") || line.Contains("FATAL:"))
                    {
                        return line;
                    }
                }
            }
            catch (Exception exception)
            {
                Plugin.Logger?.LogDebug("[Tunnel] 会话日志轮询失败：" + exception.Message);
            }

            return null;
        }

        /// <summary>
        /// 失败时的现场快照：本机全部 IPv4、et* 虚拟网卡、easytier 进程、
        /// 战斗网/发现网虚拟 IP 是否在位。写进 Player.log，用于远程排障。
        /// </summary>
        public static void DumpDiagnostics(string reason)
        {
            try
            {
                var lines = new System.Collections.Generic.List<string>
                {
                    "[TunnelDiag] ===== " + reason + " @ " + DateTime.Now.ToString("HH:mm:ss") + " ====="
                };
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.OperationalStatus != OperationalStatus.Up)
                        continue;
                    IPInterfaceProperties properties = nic.GetIPProperties();
                    if (properties == null)
                        continue;
                    foreach (UnicastIPAddressInformation info in properties.UnicastAddresses)
                    {
                        if (info?.Address?.AddressFamily == AddressFamily.InterNetwork)
                            lines.Add($"[TunnelDiag] nic {nic.Name}: {info.Address}");
                    }
                }
                foreach (Process proc in Process.GetProcessesByName("easytier-core"))
                {
                    lines.Add($"[TunnelDiag] easytier-core pid={proc.Id} started={proc.StartTime:HH:mm:ss}");
                }
                lines.Add("[TunnelDiag] battle host ip present: " + IsVirtualIpPresent(ConnectionCode.HostVirtualIp) +
                    ", guest ip present: " + IsVirtualIpPresent(ConnectionCode.GuestVirtualIp) +
                    "（注意：host ip 在客机侧、guest ip 在房主侧恒为 False，属正常——各端只看得到自己的战斗网 IP）");
                // 会话日志里**最后一条**战斗网链路判定：进不了房最常见的原因就是打洞
                // 失败只剩中继（LINK=relay 且 peer 表 rx/tx 全 0 B，29600 其实不通），
                // 此时只有发现网兜底路径还能救回整局。旧诊断只列网卡，看不到这一维。
                string lastBattleLink = null;
                try
                {
                    if (!string.IsNullOrEmpty(_currentSessionLogPath) &&
                        System.IO.File.Exists(_currentSessionLogPath))
                    {
                        foreach (string line in ReadSessionLogLines(_currentSessionLogPath))
                        {
                            if (line.IndexOf("LINK=", StringComparison.Ordinal) >= 0)
                                lastBattleLink = line;
                        }
                    }
                }
                catch
                {
                    // 诊断本身失败不影响流程。
                }
                lines.Add("[TunnelDiag] 战斗网链路: " + (lastBattleLink ?? "（会话日志无 LINK= 记录）"));
                lines.Add("[TunnelDiag] 会话日志目录: " + SessionLogDirectory);
                foreach (string line in lines)
                    Plugin.Logger.LogWarning(line);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogWarning($"[TunnelDiag] 快照失败: {ex.Message}");
            }
        }

        private static bool StartScript(string script, string role, out string error)
        {
            error = null;
            string coreExe = ResolveCoreExe();
            if (coreExe == null)
            {
                error = "找不到联机运行时 easytier-core.exe（应在 Shadowverse\\EasyTier\\ 文件夹）";
                Plugin.Logger.LogWarning($"[Tunnel] {error}");
                return false;
            }

            // 会话日志：提权脚本内部（防火墙/扫描/领取/战斗网）的每一步都落盘，
            // 排障时把这个文件连同 Player.log 一起发来即可定位到具体步骤。
            string logPath;
            try
            {
                System.IO.Directory.CreateDirectory(SessionLogDirectory);
                logPath = System.IO.Path.Combine(SessionLogDirectory,
                    "tunnel-" + (role == "客机" ? "guest" : "host") + "-" +
                    DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
            }
            catch
            {
                // 兜底文件名必须同样带时间戳：固定名会被多场会话追加，
                // SessionBattleStarted/SessionHostLobbyIp/PollSessionFailure
                // 就会读进上一场的标记（旧标志绕过就绪门的复现路径）。
                logPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "shadowbus-tunnel-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
            }
            script = script.Replace("__SESSION_LOG__", logPath);
            _currentSessionLogPath = logPath;
            // 新会话必须清掉上一场的"战斗网已启动"标志：同局换角色/重试时，
            // 旧日志会话的该行会让就绪门（SessionBattleStarted）被旧标志绕过。
            _sessionBattleStarted = false;
            _sessionHostLobbyIp = null;
            _nextLobbyIpPollAt = 0;
            script = script.Replace("__CORE_EXE__", coreExe);
            script = script.Replace("__CLI_EXE__",
                System.IO.Path.Combine(System.IO.Path.GetDirectoryName(coreExe) ?? ".", "easytier-cli.exe"));
            // 永久留档：把实际下发的提权脚本存到会话日志旁，排障时能直接看到
            // 脚本内容（并可用 PS Parser 离线体检）。
            try
            {
                System.IO.File.WriteAllText(logPath + ".gen.ps1", script);
            }
            catch
            {
                // 写不出 dump 不影响会话本身。
            }
            var start = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"" +
                    script + "\"",
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            try
            {
                Plugin.Logger.LogInfo($"[Tunnel] 启动联机会话（{role}），等待管理员授权；会话日志: {logPath}");
                Process.Start(start);
                // 提权脚本第一件事就是写会话日志；10 秒后还没落盘说明脚本压根没跑
                // （解析失败/授权异常等，窗口隐藏看不到）——留一条醒目告警，排障
                // 不用对着空目录猜。
                string expectedLog = logPath;
                System.Threading.Tasks.Task.Delay(10000).ContinueWith(task =>
                {
                    if (!System.IO.File.Exists(expectedLog))
                        Plugin.Logger.LogWarning(
                            "[Tunnel] 提权脚本启动 10 秒后会话日志仍未生成（" + expectedLog + "）；" +
                            "脚本可能没有运行（如 PowerShell 解析失败或授权被取消），联机组网将不可用。");
                });
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message.Contains("已被取消")
                    ? "管理员授权被取消，无法创建虚拟网卡"
                    : $"无法启动联机运行时: {ex.Message}";
                Plugin.Logger.LogWarning($"[Tunnel] {error}");
                return false;
            }
        }

        // ---------------------------------------------------------------- 提权脚本模板
        // 约束：脚本内一律只用单引号字符串（整个脚本作为 powershell -Command 的
        // 双引号参数传入），不出现双引号；C# 侧用普通拼接避免花括号转义问题。

        private static string FirewallLines(int gamePort)
        {
            // netsh 输出是本地化中文，经控制台编码捕获必成乱码，所以只记退出码：
            // add 步骤 0=ok 其它=FAILED；delete 步骤规则不存在也返回 1，属正常，只记数字。
            return
                "$ErrorActionPreference='SilentlyContinue';" +
                "$log='__SESSION_LOG__';" +
                // ⚠️ 2026-10-16（加入房间卡死根因）：会话日志是「游戏读、脚本写」的共享
                // 文件。游戏侧读句柄过去用默认共享模式（FileShare.Read），会**拒绝并发
                // 写入**；脚本的 Add-Content 一旦撞上读窗口就抛 IOException，又被
                // $ErrorActionPreference='SilentlyContinue' 静默吞掉 ⇒ 那一行永久丢失。
                // 21:06 局实测：客机日志恰好丢了 'battle instance started' ⇒
                // SessionBattleStarted() 永远 false ⇒ 加入房间卡满 180 秒超时（而其实
                // 战斗网 IP 在位、发现网链路也通）。⇒ 写失败必须重试（最多 ~1.5s），
                // 关键标记另外落一个**没人读取**的 sidecar（.mark），与读窗口彻底无关。
                "function W($m){ $t=('['+(Get-Date -Format 'HH:mm:ss')+'] '+$m); for($i=0;$i -lt 10;$i++){ try{ Add-Content -LiteralPath $log -Value $t -ErrorAction Stop; return }catch{ Start-Sleep -Milliseconds 150 } } };" +
                "function M($m){ try{ Set-Content -LiteralPath ($log+'.mark') -Value $m -ErrorAction Stop }catch{ } };" +
                "W 'session start';" +
                "netsh advfirewall firewall delete rule name='" + FirewallRuleName + "' | Out-Null;" +
                "W ('firewall delete: exit='+$LASTEXITCODE);" +
                "netsh advfirewall firewall add rule name='" + FirewallRuleName + "' dir=in action=allow protocol=TCP localport=" + gamePort + " remoteip=10.0.0.0/8,172.16.0.0/12,192.168.0.0/16 | Out-Null;" +
                "W ('firewall add game port " + gamePort + ": '+$(if($LASTEXITCODE -eq 0){'ok'}else{'FAILED exit='+$LASTEXITCODE}));" +
                // IPv6 直连：客机经全球 IPv6 访问本机游戏端口（/sbjoin 领取密钥）。
                "netsh advfirewall firewall delete rule name='" + FirewallRuleName + "6' | Out-Null;" +
                "netsh advfirewall firewall add rule name='" + FirewallRuleName + "6' dir=in action=allow protocol=TCP localport=" + gamePort + " remoteip=any | Out-Null;" +
                "W ('firewall add game port v6: '+$(if($LASTEXITCODE -eq 0){'ok'}else{'FAILED exit='+$LASTEXITCODE}));" +
                "netsh advfirewall firewall delete rule name='ShadowbusEasyTier' | Out-Null;" +
                "netsh advfirewall firewall add rule name='ShadowbusEasyTier' dir=in action=allow program='__CORE_EXE__' | Out-Null;" +
                "W ('firewall add easytier program: '+$(if($LASTEXITCODE -eq 0){'ok'}else{'FAILED exit='+$LASTEXITCODE}));";
        }

        /// <summary>
        /// 战斗网「连接类型」探针 —— 判断 host↔guest 的游戏流量到底走
        /// 「直连 P2P（LAN 打洞成功）」还是「经中继节点转发」。
        ///
        /// 背景：EasyTier 在同一物理局域网内会自动尝试 LAN P2P 打洞，绕过中继节点。
        /// 这与真实跨网场景（两端天各一方，只能靠公网会合节点中转）的**路径性质不同**，
        /// 可能掩盖时序 / 超时 / 重传类缺陷。所以联机测试时必须能一眼看出实际走的是哪条路，
        /// 否则「完美复刻虚拟局域网」这个前提就不成立。
        ///
        /// 判据取 <c>route</c> 表（<c>easytier-cli route</c>）：每行描述「到某个 peer 怎么走」，
        /// 其中 <c>next_hop</c> 是下一跳。
        ///   · 对端那一行的 <c>next_hop == 对端自身虚拟 IP</c> ⇒ 直连（P2P 打洞成功）；
        ///   · <c>next_hop</c> 是第三方 IP（会合节点） ⇒ 经中继转发。
        /// 该行里对端 IP 会出现两次（一次作 ipv4、一次作 next_hop）才判为直连。
        /// 另外把 <c>peer</c> 表整表打出来（含 cost / lat_ms / loss_rate / tunnel_proto），
        /// 便于人工核对。
        ///
        /// <paramref name="waitSeconds"/> &gt; 0 时先有界轮询等对端出现（最多该秒数），
        /// 避免在客机尚未入网时打出一张空表。
        /// </summary>
        private static string BattleLinkProbeLines(
            string rpcPortal, string peerIp, string label, int waitSeconds)
        {
            string ipPattern = peerIp.Replace(".", "\\.");
            var ps = new System.Text.StringBuilder();

            if (waitSeconds > 0)
            {
                ps.Append("$linkDeadline=(Get-Date).AddSeconds(").Append(waitSeconds).Append(");");
                ps.Append("while((Get-Date) -lt $linkDeadline){ ");
                ps.Append("$wp=(& $cli -p '").Append(rpcPortal).Append("' peer 2>&1 | Out-String); ");
                ps.Append("if($wp -match '").Append(ipPattern).Append("'){ break }; ");
                ps.Append("Start-Sleep -Seconds 3 };");
            }

            ps.Append("try{ $lp=(& $cli -p '").Append(rpcPortal).Append("' peer 2>&1 | Out-String); ");
            ps.Append("W ('").Append(label).Append(" peer table: '+($lp -replace '\\r?\\n',' | ')) }");
            ps.Append("catch{ W '").Append(label).Append(" peer query failed' };");

            ps.Append("try{ $lr=(& $cli -p '").Append(rpcPortal).Append("' route 2>&1 | Out-String); ");
            ps.Append("W ('").Append(label).Append(" route table: '+($lr -replace '\\r?\\n',' | '));");
            // 取「对端那一行」必须按**目的地列**（表格第一列 ipv4）匹配。
            // ★2026-10-12 修正：原判据是「行内出现对端 IP 就取第一行」，而中继行的
            // `next_hop_ipv4_lat_first / next_hop_hostname_lat_first` 两列恰好也写着
            // 对端 IP 与主机名 ⇒ 取到的是中继行，于是把 1ms 的直连误报成 relay，
            // 会让人误判测试场景（实测 10.126.200.1 直连 1.021ms 被报成 relay）。
            ps.Append("$lrow=@($lr.Split([char]10) | Where-Object { $_ -match '^\\s*\\|\\s*").Append(ipPattern).Append("/' } | Select-Object -First 1);");
            ps.Append("if($lrow){ ");
            // 第 1 列 ipv4、第 2 列 hostname、第 3 列 proxy_cidrs、第 4 列 next_hop_ipv4。
            ps.Append("$lcols=@($lrow.Split([char]124)); ");
            ps.Append("$lnext=''; if($lcols.Count -gt 4){ $lnext=$lcols[4].Trim() }; ");
            // 直连 = next_hop 要么是 EasyTier 打印的 DIRECT，要么就是对端自己。
            ps.Append("$ldirect=(($lnext -eq 'DIRECT') -or ($lnext -eq '").Append(peerIp).Append("')); ");
            ps.Append("if($ldirect){ W ('").Append(label).Append(" LINK=direct(p2p) -> ").Append(peerIp).Append(": next_hop='+$lnext+' | '+$lrow.Trim()) } ");
            ps.Append("else{ W ('").Append(label).Append(" LINK=relay -> ").Append(peerIp).Append(": next_hop='+$lnext+' | '+$lrow.Trim()) } } ");
            ps.Append("else{ W ('").Append(label).Append(" LINK=unknown (no route row for ").Append(peerIp).Append(" yet)') } }");
            ps.Append("catch{ W '").Append(label).Append(" route query failed' };");

            return ps.ToString();
        }

        private static string ExitWaitLines()
        {
            int gamePid = Process.GetCurrentProcess().Id;
            // 主清理按本会话 -PassThru 记下的 PID 直接杀（提权会话是这些实例的
            // 启动者，杀自己的子进程不存在权限/枚举问题——实测 CIM 枚举在提权
            // 上下文可能静默失效，所以绝不依赖它做主清理）。之后若仍残留本包
            // 实例、且没有别的游戏实例在跑，按路径兜底全清。数量写会话日志。
            return "W ('watching for game exit (pid " + gamePid + ")');" +
                "Wait-Process -Id " + gamePid + " -ErrorAction SilentlyContinue;" +
                "W 'game exited, killing the instances this session started';" +
                "foreach($p in @($lob,$bat)){ if($p -and -not $p.HasExited){ Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } };" +
                "Start-Sleep -Milliseconds 400;" +
                "$left=@(Get-Process easytier-core -ErrorAction SilentlyContinue);" +
                "$others=@(Get-Process Shadowverse -ErrorAction SilentlyContinue);" +
                "if($left.Count -gt 0 -and $others.Count -eq 0){" +
                OurInstancesPsExpr() + " | Stop-Process -Force -ErrorAction SilentlyContinue };" +
                // 防火墙规则随会话生灭：游戏退出即删（v6 规则 remoteip=any，
                // 留着等于对整个互联网开放游戏端口）。下局会话会重新添加。
                "netsh advfirewall firewall delete rule name='ShadowbusOnline' | Out-Null;" +
                "netsh advfirewall firewall delete rule name='ShadowbusOnline6' | Out-Null;" +
                "netsh advfirewall firewall delete rule name='ShadowbusEasyTier' | Out-Null;" +
                "W ('cleanup: own pids killed, remaining easytier=' + " +
                "@(Get-Process easytier-core -ErrorAction SilentlyContinue).Count);" +
                "W 'cleanup done'";
        }

        private static string BuildHostSessionScript(string networkName, string networkSecret, int gamePort)
        {
            string lobbySecret = ConnectionCode.LobbyNetworkSecret();
            string lobbyArgs =
                "'--network-name','" + LobbyNetworkName + "','--network-secret','" + lobbySecret + "'," +
                "'-d','true','--instance-name','" + InstanceNameLobby + "'," +
                "'--listeners','tcp://0.0.0.0:" + LobbyListenerPort + "','udp://0.0.0.0:" + LobbyListenerPort + "'," +
                "'--rpc-portal','127.0.0.1:15886'" +
                PeersPsArgs(2) +
                ExtraPeersPsArgs();
            string roomArgs =
                "'--network-name','" + networkName + "','--network-secret','" + networkSecret + "'," +
                "'-i','" + ConnectionCode.HostVirtualIp + "/24'," +
                // 默认监听是 IPv4 any；补 IPv6 any 让 IPv6 直连的客机能连 11010。
                // 注意 PeersPsArgs/ExtraPeersPsArgs 都自带前导逗号，这里结尾不能再有逗号：
                // 多一个会生成 @(...,,...) 嵌套数组，Start-Process 绑定直接抛错、实例起不来。
                "'--listeners','tcp://0.0.0.0:11010','tcp://[::]:11010','udp://0.0.0.0:11010'" +
                PeersPsArgs(2) +
                ExtraPeersPsArgs() + "," +
                "'--latency-first','true','--instance-name','" + InstanceName + "','--rpc-portal','127.0.0.1:15887'";
            return
                FirewallLines(gamePort) +
                StaleKillLines() +
                CleanupLines(InstanceName, InstanceNameLobby, Process.GetCurrentProcess().Id) +
                PublicNodeProbeLines() +
                "$lob=Start-Process -FilePath '__CORE_EXE__' -ArgumentList @(" + lobbyArgs + ") -WindowStyle Hidden -PassThru;" +
                "if(-not $lob){ W 'FATAL: lobby instance failed to start' };" +
                "W ('lobby instance started pid=' + $lob.Id + ' (DHCP, listeners 11020)');" +
                // 主机侧发现网自检：等 DHCP 发地址（上限 20s，实测 ~5s），写进会话日志——
                // 客机扫描的是发现网段，主机没拿到 10.126.126.* 就等于没进发现网。
                //
                // 2026-10-17 决定保留这个「先等发现网、再起战斗网」的顺序：
                // 这段等待是**兜底性质**的，不在客机的入房关键路径上 —— 客机要十几秒
                // 才会扫到这里，主机早 5 秒或晚 5 秒拿到战斗网 IP 都不影响体感。
                // 而两个 wintun 适配器同一秒创建时出现过战斗网 TUN 起不来的间歇性失败
                // （20:13 会话），所以宁可多等，也不要冒这个险。
                "$hl=(Get-Date).AddSeconds(20);" +
                "while(-not (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object {$_.IPAddress -like '10.126.126.*' -and $_.InterfaceAlias -like 'et*'}) -and (Get-Date) -lt $hl){Start-Sleep -Milliseconds 500};" +
                "$hostLobbyIp=(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object {$_.IPAddress -like '10.126.126.*' -and $_.InterfaceAlias -like 'et*'} | Select-Object -First 1).IPAddress;" +
                "if($hostLobbyIp){ W ('lobby ip: '+$hostLobbyIp) } else { W 'WARN: discovery net gave no 10.126.126.* address in 20s (lobby instance not connected to any rendezvous node?)' };" +
                "$bat=Start-Process -FilePath '__CORE_EXE__' -ArgumentList @(" + roomArgs + ") -WindowStyle Hidden -PassThru;" +
                "if(-not $bat){ W 'FATAL: battle instance failed to start' };" +
                "W ('battle instance started pid=' + $bat.Id + ' network=" + networkName + " static " + ConnectionCode.HostVirtualIp + "');" +
                // sidecar：与日志写盘竞态无关的「战斗实例已拉起」标记（见 W/M 注释）。
                "M 'battle';" +
                // 主机侧战斗网自检：等静态 IP 出现在 et* 适配器（最多 15 秒）。
                // 战斗实例秒退/驱动失败时这里直接暴露——否则客机侧只会看到
                // /sbrules 无声超时，无法区分「路径慢」和「主机战斗网根本没起来」。
                // 15 秒仍无 IP 就把战斗实例杀掉重启一次（瞬时性 TUN 失败重试
                // 即可恢复）；再失败则告警并继续——发现网兜底路径不受影响。
                "$bl=(Get-Date).AddSeconds(20);" +
                "while(-not (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object {$_.IPAddress -eq '" + ConnectionCode.HostVirtualIp + "' -and $_.InterfaceAlias -like 'et*'}) -and (Get-Date) -lt $bl){Start-Sleep -Milliseconds 500};" +
                "$hostBattleIp=(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object {$_.IPAddress -eq '" + ConnectionCode.HostVirtualIp + "' -and $_.InterfaceAlias -like 'et*'} | Select-Object -First 1).IPAddress;" +
                "if(-not $hostBattleIp){" +
                "W 'WARN: battle net has no " + ConnectionCode.HostVirtualIp + " in 15s; restarting battle instance once';" +
                "if($bat -and -not $bat.HasExited){ Stop-Process -Id $bat.Id -Force -ErrorAction SilentlyContinue };" +
                "Start-Sleep -Seconds 2;" +
                "$bat=Start-Process -FilePath '__CORE_EXE__' -ArgumentList @(" + roomArgs + ") -WindowStyle Hidden -PassThru;" +
                "W ('battle instance restarted pid=' + $bat.Id + ' network=" + networkName + " static " + ConnectionCode.HostVirtualIp + "');" +
                "$bl=(Get-Date).AddSeconds(20);" +
                "while(-not (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object {$_.IPAddress -eq '" + ConnectionCode.HostVirtualIp + "' -and $_.InterfaceAlias -like 'et*'}) -and (Get-Date) -lt $bl){Start-Sleep -Milliseconds 500};" +
                "$hostBattleIp=(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object {$_.IPAddress -eq '" + ConnectionCode.HostVirtualIp + "' -and $_.InterfaceAlias -like 'et*'} | Select-Object -First 1).IPAddress;" +
                "};" +
                "if($hostBattleIp){ W ('battle ip: '+$hostBattleIp) } else { W 'WARN: battle net still has no " + ConnectionCode.HostVirtualIp + " after one restart (discovery-net fallback stays active)' };" +
                "if($bat.HasExited){ W ('FATAL: battle instance exited immediately (code='+$bat.ExitCode+')') };" +
                // 主机侧诊断四件套：lobby 实例活体、29600 监听、发现网 peer/route 表
                // （看主机眼里有没有客机加入）、对本机 lobby IP 的 29600 自连测试
                // （绑定/防火墙问题在这一步直接暴露）。
                "if($lob.HasExited){ W ('FATAL: lobby instance exited immediately (code='+$lob.ExitCode+')') };" +
                "$lis=Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Where-Object {$_.LocalPort -eq " + gamePort + "};" +
                "if($lis){ W ('game port " + gamePort + " listening: ok') } else { W ('WARN: game port " + gamePort + " not listening yet') };" +
                "$cli='__CLI_EXE__';" +
                "try{ $hp1=(& $cli -p '127.0.0.1:15886' peer 2>&1 | Out-String); $pc=@($hp1.Split([char]10) | Where-Object { $_.Contains('10.126.') }).Count; if($hp1.Length -gt 600){$hp1=$hp1.Substring(0,600)}; W ('lobby peers(10.126 rows='+$pc+'): '+($hp1 -replace '\\r?\\n',' | ')) }catch{ W 'lobby peers query failed' };" +
                "try{ $hr1=(& $cli -p '127.0.0.1:15886' route 2>&1 | Out-String); if($hr1.Length -gt 600){$hr1=$hr1.Substring(0,600)}; W ('lobby routes: '+($hr1 -replace '\\r?\\n',' | ')) }catch{ W 'lobby routes query failed' };" +
                "if($hostLobbyIp){ $sc=New-Object System.Net.Sockets.TcpClient; try{ $sa=$sc.BeginConnect($hostLobbyIp," + gamePort + ",$null,$null); if($sa.AsyncWaitHandle.WaitOne(2000) -and $sc.Connected){ W ('self test '+$hostLobbyIp+': ok') } else { W ('self test '+$hostLobbyIp+': no answer in 2000ms (bind/firewall?)') } }catch{ W ('self test failed: '+$_.Exception.Message) } finally{ $sc.Close() } };" +
                // 战斗网连接类型：等客机战斗实例（10.126.200.2）出现后再判定 direct/relay。
                BattleLinkProbeLines("127.0.0.1:15887", ConnectionCode.GuestVirtualIp, "battle(host)", 90) +
                RealNodeProbeLines() +
                ExitWaitLines();
        }

        /// <summary>
        /// IPv6 直连段：逐个尝试「房号@地址」里的房主地址，向房主 29600 领取
        /// 入网凭证（与发现网同端点）。全部失败则 $join 保持空，后续发现网/局域网
        /// 逻辑照常兜底。地址统一存不带方括号的形式（日志/URL/easytier -p 各自按
        /// 需要加括号）。
        /// </summary>
        private static string BuildDirectJoinLines(
            string roomId, int gamePort,
            System.Collections.Generic.IEnumerable<string> directEndpoints)
        {
            var endpoints = new System.Collections.Generic.List<string>();
            if (directEndpoints != null)
            {
                foreach (string raw in directEndpoints)
                {
                    string addr = (raw ?? string.Empty).Trim().Trim('[', ']');
                    if (addr.Length == 0 || addr.IndexOf(':') < 0)
                        continue;
                    if (!endpoints.Contains(addr))
                        endpoints.Add(addr);
                }
            }
            if (endpoints.Count == 0)
                return string.Empty;

            var ps = new System.Text.StringBuilder();
            ps.Append("$direct=@(");
            for (int i = 0; i < endpoints.Count; i++)
            {
                if (i > 0)
                    ps.Append(',');
                ps.Append('\'').Append(endpoints[i]).Append('\'');
            }
            ps.Append(");");
            ps.Append("foreach($ep in $direct){ ");
            ps.Append("W ('direct try ['+$ep+']');");
            ps.Append("try{ $rD=Invoke-RestMethod -Uri ('http://['+$ep+']:" + gamePort + "/sbjoin?id=" + roomId + "') -TimeoutSec 8; " +
                "if($rD -and $rD.s){ $join=$rD; $hostIp=$ep; W ('direct join via ['+$ep+']'); break } }");
            ps.Append("catch{ W ('direct ['+$ep+'] failed') }; ");
            ps.Append("}");
            return ps.ToString();
        }

        private static string BuildGuestSessionScript(
            string roomId, int gamePort,
            System.Collections.Generic.IEnumerable<string> directEndpoints = null,
            System.Collections.Generic.IEnumerable<string> hostPeers = null)
        {
            string lobbySecret = ConnectionCode.LobbyNetworkSecret();
            // 客机 -p：房主合成码携带的节点优先（=房主实际所在的会合点，保证相遇），
            // 自己解析的列表补位。
            var guestPeers = ResolveGuestPeers(hostPeers);
            var guestPeersSb = new System.Text.StringBuilder();
            foreach (string peer in guestPeers)
            {
                // 纵深防御：合成码节点/动态池虽然各自源头已过滤，-p 出口再过一次
                // 白名单，保证没有任何未校验字符串能进提权命令行。
                if (!IsSafeNodeUrl(peer))
                    continue;
                guestPeersSb.Append(",'-p','").Append(peer).Append("'");
            }
            string guestPeersArgs = guestPeersSb.ToString();
            string lobbyArgs =
                "'--network-name','" + LobbyNetworkName + "','--network-secret','" + lobbySecret + "'," +
                "'-d','true','--instance-name','" + GuestInstanceNameLobby + "'," +
                "'--no-listener','--rpc-portal','127.0.0.1:15888'" +
                guestPeersArgs +
                ExtraPeersPsArgs();
            return
                FirewallLines(gamePort) +
                // 客机也要清残留（2026-10-05）：旧会话（尤其是同局早先当过房主）的
                // 实例占着战斗网 IP，会把新连接引到死网络。
                StaleKillLines() +
                CleanupLines(GuestInstanceName, GuestInstanceNameLobby, Process.GetCurrentProcess().Id) +
                // 同机房主优先：本机 127.0.0.1 直接应答时跳过发现网，一个实例都不用开。
                "$join=$null;$hostIp=$null;" +
                // IPv6 直连次之：逐个尝试房主「房号@地址」里的地址，命中即跳过
                // 发现网（地址含方括号形式，PS 里对 URL 也要带方括号）。
                BuildDirectJoinLines(roomId, gamePort, directEndpoints) +
                // 同机回环探测（2026-10-17 提速）：先用 250ms 的 TCP 连接判端口，
                // 通了才发 HTTP 请求。
                //
                // 旧实现直接 Invoke-RestMethod -TimeoutSec 3：房主不在本机时端口是
                // 关闭的，但 PS 5.1 对 localhost 会先试 ::1 再退 IPv4，实测吃满 3 秒。
                // TcpClient 对关闭端口是立即 RST，250ms 足够；这一项单独就省 ~2.8s。
                "if(-not $join){ try{ $lc=New-Object System.Net.Sockets.TcpClient; $la=$lc.BeginConnect('127.0.0.1'," + gamePort + ",$null,$null); $lok=$false; try{ $lok=($la.AsyncWaitHandle.WaitOne(250) -and $lc.Connected) }catch{}; try{$lc.Close()}catch{}; if($lok){ $r0=Invoke-RestMethod -Uri ('http://127.0.0.1:" + gamePort + "/sbjoin?id=" + roomId + "') -TimeoutSec 3; if($r0 -and $r0.s){ $join=$r0; $hostIp='127.0.0.1'; W 'join via loopback (same-machine host)' } } else { W 'no loopback host (port closed in 250ms)' } }catch{ W 'no loopback host' } };" +
                "if(-not $join){" +
                "$lob=Start-Process -FilePath '__CORE_EXE__' -ArgumentList @(" + lobbyArgs + ") -WindowStyle Hidden -PassThru;" +
                "if(-not $lob){ W 'FATAL: lobby instance failed to start' };" +
                "W ('lobby instance started pid=' + $lob.Id + ' (DHCP, no listener)');" +
                // 公共节点可达性探测放在实例启动之后（2026-10-08 优化）：实例此刻
                // 正在连节点/DHCP 自协商，探测的 2-6 秒与组网并行，不再占关键路径。
                PublicNodeProbeLines() +
                // 等发现网 TUN 拿到 10.* 地址（DHCP 自协商，无中心分配方）。
                "$dl=(Get-Date).AddSeconds(30);" +
                "while(-not (Get-NetIPAddress -AddressFamily IPv4 | Where-Object {$_.IPAddress -like '10.*' -and $_.InterfaceAlias -like 'et*'}) -and (Get-Date) -lt $dl){Start-Sleep -Milliseconds 500};" +
                "$lobbyIp=(Get-NetIPAddress -AddressFamily IPv4 | Where-Object {$_.IPAddress -like '10.*' -and $_.InterfaceAlias -like 'et*'} | Select-Object -First 1).IPAddress;" +
                "if(-not $lobbyIp){ W 'WARN: discovery net gave no 10.* address in 30s (rendezvous nodes unreachable? falling back to LAN scan)' };" +
                "W ('lobby ip: '+$lobbyIp);" +
                // 发现网诊断三件套：实例活体、对网段 .1 的定向计时探测（超时=静默
                // 丢包→路由/中继不通，拒接=可达端口闭，秒连=通路正常）、peer/route
                // 表。探测放在最前：它会把客机↔主机的中继通路焐热，之后的 peer 表
                // 更容易看到主机；settle 从 3s 压到 1s（2026-10-08 优化，省 2s）。
                "if($lob.HasExited){ W ('FATAL: guest lobby instance exited immediately (code='+$lob.ExitCode+')') };" +
                "$cli='__CLI_EXE__';" +
                // 探测目标排除自身：客机拿到网段 .1（DHCP 次序不保证）时，.1 就是
                // 本机——探测只会测到自己头上（false 的 ok 或 no answer 都没意义）。
                // 定向探测改为 .1/.2/.3 三地址并行、总时限 5s（用户要求放宽，留足慢网试错空间）：
                // 发现网 DHCP 不保证房主拿 .1（22:33 局房主在 .2，旧探测白等 3s
                // 还探的是自己方向）。探测仍兼做中继通路预热。
                "if($lobbyIp){ $pfx=($lobbyIp.Split('.')[0..2]-join '.'); $pp=@(); foreach($n in 1,2,3){ $t=$pfx+'.'+$n; if($t -eq $lobbyIp){ W ('probe skipped: '+$t+' is this machine') } else { $c=New-Object System.Net.Sockets.TcpClient; try{ $ar=$c.BeginConnect($t," + gamePort + ",$null,$null); $pp+=,@($c,$ar,$t,[System.Diagnostics.Stopwatch]::StartNew()) }catch{ try{$c.Close()}catch{} } } }; $dl2=(Get-Date).AddMilliseconds(5000); $done=@{}; $still2=$true; while((Get-Date) -lt $dl2 -and $done.Count -lt $pp.Count){ $still2=$false;$anyOk=$false; foreach($e in $pp){ if(-not $done.ContainsKey($e[2])){ if($e[1].IsCompleted){ $done[$e[2]]=$e[0].Connected; if($done[$e[2]]){$anyOk=$true} } else { $still2=$true } } }; if($anyOk -or -not $still2){ break }; Start-Sleep -Milliseconds 50 }; foreach($e in $pp){ try{$e[0].Close()}catch{}; if(-not $done.ContainsKey($e[2])){ $done[$e[2]]=$false } }; foreach($e in $pp){ if($done[$e[2]]){ W ('probe '+$e[2]+':" + gamePort + " ok in '+$e[3].ElapsedMilliseconds+'ms (path alive)') } else { W ('probe '+$e[2]+':" + gamePort + " no answer in '+$e[3].ElapsedMilliseconds+'ms') } } };" +
                // 2026-10-17 提速：settle 1s → 400ms。这里只等 peer/route 表刷新，
                // 下面的 scan 不依赖它（scan 直接连游戏端口）。1 秒是旧实现留的余量。
                "Start-Sleep -Milliseconds 400;" +
                "try{ $gp1=(& $cli -p '127.0.0.1:15888' peer 2>&1 | Out-String); $pc=@($gp1.Split([char]10) | Where-Object { $_.Contains('10.126.') }).Count; if($gp1.Length -gt 600){$gp1=$gp1.Substring(0,600)}; W ('lobby peers(10.126 rows='+$pc+'): '+($gp1 -replace '\\r?\\n',' | ')) }catch{ W 'lobby peers query failed' };" +
                "try{ $gr1=(& $cli -p '127.0.0.1:15888' route 2>&1 | Out-String); if($gr1.Length -gt 600){$gr1=$gr1.Substring(0,600)}; W ('lobby routes: '+($gr1 -replace '\\r?\\n',' | ')) }catch{ W 'lobby routes query failed' };" +
                // 汇总所有私网 /24 前缀：本机各网卡 + 固定兜底段（EasyTier DHCP
                // 池默认落在 10.126.126.x；10.126.125 为发现网预留段；拿到发现网
                // 地址后 10.0.0 不再补——那一段在跨网场景里只会拖慢每轮扫描）。
                "$prefixes=New-Object System.Collections.Generic.List[string];" +
                "Get-NetIPAddress -AddressFamily IPv4 | ForEach-Object { $a=$_.IPAddress; if($a -like '10.*' -or $a -like '192.168.*' -or ($a -like '172.*' -and [int]$a.Split('.')[1] -ge 16 -and [int]$a.Split('.')[1] -le 31)){ $p=($a.Split('.'))[0..2] -join '.'; if(-not $prefixes.Contains($p)){$prefixes.Add($p)} } };" +
                "if(-not $lobbyIp -and -not $prefixes.Contains('10.0.0')){$prefixes.Add('10.0.0')};" +
                "if(-not $prefixes.Contains('10.126.126')){$prefixes.Add('10.126.126')};" +
                "if(-not $prefixes.Contains('10.126.125')){$prefixes.Add('10.126.125')};" +
                "W ('scan prefixes: '+($prefixes -join ','));" +
                "$ips=@();foreach($p in $prefixes){ 1..254 | ForEach-Object { $ips+=$p+'.'+$_ } };" +
                // 扫描候选排除本机地址：扫描自己只会白费一轮候选（自己没监听时
                // 静默失败；曾当过房主时更会跟自己的旧房间对话）。
                "$own=@(Get-NetIPAddress -AddressFamily IPv4 | ForEach-Object {$_.IPAddress});" +
                "$ips=@($ips | Where-Object { $own -notcontains $_ });" +
                "W ('scan self-excluded: '+($own -join ','));" +
                // 领取循环：单线程异步扇出（762 个 BeginConnect 一次全发，轮询收割）。
                // 历史教训：旧实现用 [Parallel]::ForEach(数组,{脚本块})，PS 5.1 直接抛
                // 「找不到 ForEach 的重载」，又被脚本开头的 SilentlyContinue 吞掉——
                // 扫描从未真正发出过一个连接（2026-10-08 复现确诊，跨网 0 候选的总根因）。
                // 脚本块委托在线程池线程上也没有 runspace，Parallel 路线在 PS 5.1 下不可用。
                "for($try=0;$try -lt 8 -and -not $join;$try++){" +
                "$pending=@();" +
                "foreach($one in $ips){ $c=New-Object System.Net.Sockets.TcpClient; try{ $ar=$c.BeginConnect($one," + gamePort + ",$null,$null); $pending+=,@($c,$ar,$one) }catch{ try{$c.Close()}catch{} } };" +
                "$dl=(Get-Date).AddMilliseconds(4000);$hitIps=@();" +
                "while((Get-Date) -lt $dl){ $still=$false; foreach($e in $pending){ if($e[1].IsCompleted){ if($e[0].Connected){ $hitIps+=,$e[2] } } else { $still=$true } }; if($hitIps.Count -gt 0 -or -not $still){ break }; Start-Sleep -Milliseconds 60 };" +
                "foreach($e in $pending){ try{$e[0].Close()}catch{} };" +
                "W ('scan try '+$try+': '+$hitIps.Count+' candidate(s)');" +
                "foreach($ip in $hitIps){ " +
                "try{ $r=Invoke-RestMethod -Uri ('http://'+$ip+':" + gamePort + "/sbjoin?id=" + roomId + "') -TimeoutSec 8; if($r -and $r.s){ $join=$r; $hostIp=$ip; W ('credential received from '+$ip); break } }catch{ W ('query '+$ip+' failed') } };" +
                "if(-not $join){ Start-Sleep -Seconds 2 } } };" +
                "if(-not $join){ try{ $gf1=(& $cli -p '127.0.0.1:15888' peer 2>&1 | Out-String); $fpc=@($gf1.Split([char]10) | Where-Object { $_.Contains('10.126.') }).Count; if($gf1.Length -gt 600){$gf1=$gf1.Substring(0,600)}; W ('final lobby peers(10.126 rows='+$fpc+'): '+($gf1 -replace '\\r?\\n',' | ')) }catch{ W 'final lobby peers query failed' }; if($lob -and -not $lob.HasExited){ Stop-Process -Id $lob.Id -Force -ErrorAction SilentlyContinue }; W 'FAILED: no host answered after 8 retries (room not found or host offline)'; exit 2 };" +
                // 凭证校验：网名由房号确定，可本地验证——拒绝错误/恶意应答。
                "if($join.n -ne 'SBR" + roomId + "'){ if($lob -and -not $lob.HasExited){ Stop-Process -Id $lob.Id -Force -ErrorAction SilentlyContinue }; W ('FAILED: credential name mismatch: '+$join.n); exit 3 };" +
                // 同机回环不能作为 EasyTier 对端地址（实测 connect 报 10049）：
                // 换本机私网 IP——与房主同机，等价可达其 0.0.0.0:11010 监听。
                "if($hostIp -eq '127.0.0.1'){ " +
                "$self=(Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -like '192.168.*' -or $_.IPAddress -like '10.*' -or $_.IPAddress -like '172.*' } | Select-Object -First 1).IPAddress; " +
                "if($self){ $hostIp=$self; W ('loopback substituted with '+$self) } };" +
                // 战斗网：直连应答者（IPv6 直连/发现网/物理局域网/本机私网可达）+ 公共节点兜底跨网。
                // IPv6 字面量要带方括号。
                "$n=$join.n;$sec=$join.s;" +
                "$hip=$hostIp; if($hip -match ':'){ $hip=('['+$hip+']') };" +
                "$roomArgs=@('--network-name',$n,'--network-secret',$sec,'-i','" + ConnectionCode.GuestVirtualIp + "/24','--instance-name','" + GuestInstanceName + "','--no-listener','--latency-first','true','-p',('tcp://'+$hip+':11010')" + guestPeersArgs + ExtraPeersPsArgs() + ",'--rpc-portal','127.0.0.1:15889');" +
                "$bat=Start-Process -FilePath '__CORE_EXE__' -ArgumentList $roomArgs -WindowStyle Hidden -PassThru;" +
                "if(-not $bat){ W 'FATAL: battle instance failed to start' };" +
                "W ('battle instance started via '+$hostIp+':11010 pid='+$bat.Id);" +
                // sidecar：与日志写盘竞态无关的「战斗实例已拉起」标记（见 W/M 注释）。
                "M 'battle';" +
                // 战斗网会合诊断：两台战斗实例是否真的成 peer。+8s 首查（正处
                // 游戏侧 /sbrules 重试窗口内），+33s 复查兜底。15889=客机战斗实例
                // 的 rpc-portal；peer 表里应出现 10.126.200.1（房主战斗实例）。
                "Start-Sleep -Seconds 8;" +
                BattleLinkProbeLines("127.0.0.1:15889", ConnectionCode.HostVirtualIp, "battle(guest@8s)", 0) +
                "Start-Sleep -Seconds 25;" +
                BattleLinkProbeLines("127.0.0.1:15889", ConnectionCode.HostVirtualIp, "battle(guest@33s)", 0) +
                RealNodeProbeLines() +
                ExitWaitLines();
        }
    }
}
