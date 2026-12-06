using System;
using System.Net;
using System.Collections.Generic;
using System.Linq;
using Shadowbus.Server.Core;
using Shadowbus.Server.Network;
using Shadowbus.Server.Room;
using Shadowbus.Server.SocketIO;
using Wizard;
using Wizard.RoomMatch;
using GamePlayer = Shadowbus.Server.Room.Player;

namespace Shadowbus.Server
{
    /// <summary>
    /// Owns the host Socket.IO endpoint and the room metadata used by the
    /// offline HTTP task adapter. Realtime gameplay is handled by the game's
    /// native RealTimeNetworkAgent, not by a second custom client.
    /// </summary>
    public static class OnlineRuntime
    {
        private static SocketIoServer _server;
        private static ServerConfig _config;
        private static bool _isInitialized;

        public static bool IsEnabled { get; private set; }
        public static bool IsServerRunning => _server != null && _server.IsRunning;
        /// <summary>当前对战室 ID（房主会话有效）。</summary>
        public static string RoomCode => CurrentRoomInfo?.RoomId;
        public static string SocketIoUrl { get; private set; }
        public static RoomInfoMessage CurrentRoomInfo { get; private set; }
        public static JoinSuccessResponse LastJoinSuccess { get; private set; }

        /// <summary>当前生效的房间规则：客机用进房领取的快照，优先于房主视角的当前房信息。</summary>
        public static RoomRules EffectiveRules =>
            LastJoinSuccess?.Rules ?? CurrentRoomInfo?.Rules;

        /// <summary>客机加入进行中的房号（BeginGuestJoin 与 CompleteGuestJoin 之间）。</summary>
        private static string _pendingGuestRoomId;

        /// <summary>
        /// 客机待用的直连上下文（来自「房号@地址#节点」合成码，均已验证）：
        /// IPv6 地址 + 房主会合节点清单。粘贴时暂存（OK 后游戏只回传 6 位房号，
        /// 上下文走这个旁路），BeginGuestJoin 消费后清空——残留最坏只会多几次
        /// 失败的直连尝试，无害。
        /// </summary>
        private static System.Collections.Generic.List<string> _stagedGuestDirectEndpoints;
        private static System.Collections.Generic.List<string> _stagedHostPeers;

        /// <summary>粘贴合成码时由输入补丁调用，暂存直连地址与房主节点清单。</summary>
        private static string _stagedGuestRoomId;

        /// <summary>清空暂存（解析失败 / 粘贴了普通房号时调用）。</summary>
        internal static void StageGuestContext(
            System.Collections.Generic.List<string> endpoints,
            System.Collections.Generic.List<string> hostPeers)
        {
            StageGuestContext(null, endpoints, hostPeers);
        }

        /// <summary>
        /// 暂存合成码解析出的直连上下文。<paramref name="roomId"/> 是这份上下文所属的
        /// 房号：消费时只有房号一致才采用（否则粘贴 A 房的合成码、取消后再输 B 房的
        /// 6 位房号，就会拿 A 的 IPv6/节点去连 B）。
        /// </summary>
        internal static void StageGuestContext(
            string roomId,
            System.Collections.Generic.List<string> endpoints,
            System.Collections.Generic.List<string> hostPeers)
        {
            _stagedGuestRoomId = roomId;
            _stagedGuestDirectEndpoints = endpoints;
            _stagedHostPeers = hostPeers;
            Plugin.Logger.LogInfo(
                $"[OnlineRuntime] 合成码已暂存：房号 {roomId ?? "<无>"}，" +
                $"IPv6 地址 {endpoints?.Count ?? 0} 个，房主节点 {hostPeers?.Count ?? 0} 条");
        }

        /// <summary>
        /// 房主的 IPv6 直连地址（建房时探测，最多 4 个）；空列表=本机没有全球 IPv6。
        /// </summary>
        public static System.Collections.Generic.IReadOnlyList<string> HostDirectEndpoints { get; private set; }
            = new System.Collections.Generic.List<string>();

        /// <summary>
        /// 「房号@地址#节点」合成码：房主把它整串发给朋友，客机整串粘贴进房号输入框
        /// 即可 IPv6 直连 + 沿用房主的会合节点（保证双方相遇）。缺段时逐级退化：
        /// 无 IPv6 → 纯房号@节点；都无 → 纯房号（原行为）。
        /// </summary>
        public static string CombinedRoomCode
        {
            get
            {
                string roomId = CurrentRoomInfo?.RoomId;
                if (string.IsNullOrEmpty(roomId))
                    return null;
                var peers = TunnelManager.ResolvePeers();
                string code = roomId;
                if (HostDirectEndpoints.Count > 0)
                    code += "@" + string.Join(";", HostDirectEndpoints);
                if (peers.Count > 0)
                    code += "#" + string.Join(";", peers.GetRange(0, Math.Min(2, peers.Count)));
                return code;
            }
        }

        /// <summary>
        /// 解析客机粘贴的合成码：提取房号、IPv6 直连地址（必须能解析为全球 IPv6）
        /// 与房主会合节点清单（tcp/udp/wss:// 自识别）。返回 false 时 error 给出原因。
        /// </summary>
        public static bool TryParseCombinedRoomCode(
            string pasted, out string roomId,
            out System.Collections.Generic.List<string> directEndpoints,
            out System.Collections.Generic.List<string> hostPeers,
            out string error)
        {
            roomId = null;
            directEndpoints = null;
            hostPeers = null;
            error = null;
            string trimmed = (pasted ?? string.Empty).Trim();

            // 节点自识别（tcp/udp/wss:// 开头），从串中摘出后余下部分是 房号@地址。
            var peers = new System.Collections.Generic.List<string>();
            var nodeMatches = System.Text.RegularExpressions.Regex.Matches(
                trimmed, "(?:tcp|udp|ws|wss)://[^\\s@#;]+");
            foreach (System.Text.RegularExpressions.Match m in nodeMatches)
            {
                if (!peers.Contains(m.Value) && TunnelManager.IsSafeNodeUrl(m.Value))
                    peers.Add(m.Value);
            }
            if (peers.Count > 0)
            {
                hostPeers = peers;
                trimmed = System.Text.RegularExpressions.Regex.Replace(
                    trimmed, "(?:tcp|udp|ws|wss)://[^\\s@#;]+(;)?", "").Trim();
                trimmed = trimmed.TrimEnd('#');
            }

            int at = trimmed.IndexOf('@');
            if (at < 0)
            {
                if (!ConnectionCode.IsValidRoomId(trimmed))
                {
                    error = "房号格式不正确：请输入 6 位数字对战室 ID";
                    return false;
                }
                roomId = trimmed;
                return true;
            }

            string idPart = trimmed.Substring(0, at).Trim();
            string addrPart = trimmed.Substring(at + 1);
            if (!ConnectionCode.IsValidRoomId(idPart))
            {
                error = "房号格式不正确：@ 前应为 6 位数字对战室 ID";
                return false;
            }
            var endpoints = new System.Collections.Generic.List<string>();
            foreach (string piece in addrPart.Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = piece.Trim().Trim('[', ']');
                IPAddress parsed;
                if (IPAddress.TryParse(candidate, out parsed) &&
                    parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 &&
                    !candidate.StartsWith("fc", StringComparison.OrdinalIgnoreCase) &&
                    !candidate.StartsWith("fd", StringComparison.OrdinalIgnoreCase) &&
                    !candidate.StartsWith("fe8", StringComparison.OrdinalIgnoreCase) &&
                    !candidate.StartsWith("fe9", StringComparison.OrdinalIgnoreCase) &&
                    !candidate.StartsWith("fea", StringComparison.OrdinalIgnoreCase) &&
                    !candidate.StartsWith("feb", StringComparison.OrdinalIgnoreCase) &&
                    candidate != "::1")
                {
                    if (!endpoints.Contains(candidate))
                        endpoints.Add(candidate);
                }
            }
            if (endpoints.Count == 0 && hostPeers == null)
            {
                error = "合成码里没有有效的 IPv6 地址或节点清单；请确认复制的是完整串";
                return false;
            }
            roomId = idPart;
            directEndpoints = endpoints;
            return true;
        }

        private static DateTime _guestJoinStartedUtc;
        public static string LastError { get; private set; }

        private static PlayerDeck _localBattleDeck;

        // —— mod 卡数据一致性核对（ModCardSync）——
        // 双方各自把「卡组涉及的 Mods/CardMaster 文件指纹表」报到房主服务器，
        // 两表齐了立即比对；开战前 TryBeginMatched 再做一次终检。
        // 房主在主线程上报、客机表从 socket 线程（/sbfp）进来，全部走 _fingerprintLock；
        // 否则两侧同时登记时比对结论可能被互相覆盖，导致不一致被漏放。
        private static readonly object _fingerprintLock = new object();
        private static Dictionary<string, string> _hostDeckFingerprints;
        private static Dictionary<string, string> _guestDeckFingerprints;
        private static string _fingerprintMismatchReason;

        // 客机上报的插件版本（/sbfp 的 ver 参数）。旧版本客机不发这个字段，
        // 此时保持 null——开战闸门对「版本未知」只放行不拦截，免得旧客户端
        // 被永久挡在门外。
        private static string _guestPluginVersion;

        /// <summary>清空双方的 mod 卡指纹表（建房/进房/离房时）。</summary>
        public static void ResetDeckFingerprints()
        {
            lock (_fingerprintLock)
            {
                _hostDeckFingerprints = null;
                _guestDeckFingerprints = null;
                _fingerprintMismatchReason = null;
                _guestPluginVersion = null;
            }
        }

        /// <summary>房主本地选卡组后登记指纹表；对方表已在时立即比对。</summary>
        public static bool ReportHostDeckFingerprints(
            Dictionary<string, string> table, out string reason)
        {
            lock (_fingerprintLock)
            {
                _hostDeckFingerprints = table;
                reason = null;
                // 再战换卡组会重新上报：旧比对结论以本轮两表为准，先清掉。
                _fingerprintMismatchReason = null;
                if (_guestDeckFingerprints != null &&
                    !ModCardSync.TryCompareTables(_hostDeckFingerprints, _guestDeckFingerprints, out reason))
                {
                    _fingerprintMismatchReason = reason;
                    Plugin.Logger.LogWarning($"[OnlineRuntime] mod 卡指纹不一致: {reason}");
                    return false;
                }
                return true;
            }
        }

        /// <summary>房主服务器收到客机上报（/sbfp）后的登记与比对。</summary>
        public static bool ReportGuestDeckFingerprints(
            Dictionary<string, string> table, out string reason)
        {
            lock (_fingerprintLock)
            {
                _guestDeckFingerprints = table;
                reason = null;
                _fingerprintMismatchReason = null;
                if (_hostDeckFingerprints != null &&
                    !ModCardSync.TryCompareTables(_hostDeckFingerprints, _guestDeckFingerprints, out reason))
                {
                    _fingerprintMismatchReason = reason;
                    Plugin.Logger.LogWarning($"[OnlineRuntime] mod 卡指纹不一致: {reason}");
                    return false;
                }
                return true;
            }
        }

        /// <summary>开战终检：双方指纹表都已上报且比对一致。</summary>
        public static bool AreDeckFingerprintsConsistent(out string reason)
        {
            lock (_fingerprintLock)
            {
                if (_hostDeckFingerprints == null || _guestDeckFingerprints == null)
                {
                    reason = "对方卡组的 mod 卡数据指纹尚未上报（可能仍在选卡组，或对方还是旧版本插件）";
                    return false;
                }
                reason = _fingerprintMismatchReason;
                return reason == null;
            }
        }

        /// <summary>本机插件版本（与 Shadowbus.csproj 的 &lt;Version&gt; 同步）。</summary>
        public static string PluginVersion => ShadowbusBuildInfo.Version;

        /// <summary>登记客机上报的插件版本（/sbfp 的 ver 参数）。</summary>
        public static void ReportGuestVersion(string version)
        {
            lock (_fingerprintLock)
            {
                _guestPluginVersion = string.IsNullOrEmpty(version) ? null : version;
            }
        }

        /// <summary>
        /// 开战前的「两端插件版本一致」终检。
        ///
        /// 2026-10-09 丝碧涅局实测：两端 build 相差一天
        /// （房主 2026-10-08 16:53:49Z / 客机 2026-10-09 07:44:46Z，都标 2.7.0），
        /// 却照常开战并打出不同步——同步逻辑本身在两端就不一样，任何后续修补都
        /// 无法在这种组合下生效。宁可不开战，也不能让两台跑不同代码。
        ///
        /// 只在「客机明确上报了版本且与主机不同」时返回 false；客机是旧版本
        /// （不发 ver）时返回 true。
        /// </summary>
        public static bool ArePluginVersionsConsistent(out string reason)
        {
            lock (_fingerprintLock)
            {
                if (string.IsNullOrEmpty(_guestPluginVersion) ||
                    string.Equals(
                        _guestPluginVersion,
                        ShadowbusBuildInfo.Version,
                        StringComparison.Ordinal))
                {
                    reason = null;
                    return true;
                }

                reason =
                    $"两端插件版本不一致：房主 {ShadowbusBuildInfo.Version} / " +
                    $"客机 {_guestPluginVersion}。同步逻辑在两端不同，强行开战必然失步——" +
                    "请把两台 BepInEx\\plugins\\Shadowbus.dll 换成同一个文件再联机";
                return false;
            }
        }

        /// <summary>
        /// 诊断用：分别回报两侧指纹表是否已到，供开战闸门告警/看门狗说明「缺的是哪一侧」。
        /// </summary>
        public static void GetDeckFingerprintReportState(
            out bool hostReported,
            out bool guestReported,
            out string mismatchReason)
        {
            lock (_fingerprintLock)
            {
                hostReported = _hostDeckFingerprints != null;
                guestReported = _guestDeckFingerprints != null;
                mismatchReason = _fingerprintMismatchReason;
            }
        }

        /// <summary>
        /// 客机把指纹表上报给房主（战斗网内的 /sbfp 端点）。返回 false 时
        /// reason 是给用户看的拒绝原因（网络失败或房主侧比对不一致）。
        /// </summary>
        public static bool ReportDeckFingerprintsToHost(
            Dictionary<string, string> table, out string reason)
        {
            reason = null;
            try
            {
                // 2026-10-08 22:00 局确诊：上报链路从未通过过——发送端把表包成
                // {"files":{...}}，主机端却按裸表 Dictionary<string,string> 解析，
                // 嵌套对象必然 400。此前从没暴露是因为客机第一次走到选卡组。
                // 现在发送裸表，与主机端解析严格对称。
                string payload = Newtonsoft.Json.JsonConvert.SerializeObject(
                    table ?? new Dictionary<string, string>());
                // 与 /sbjoin 一致的轻鉴权：房主侧要求 id=当前活跃房间，缺了直接 404。
                string roomId = CurrentRoomInfo?.RoomId;
                // 地址双路：**已验证可用的那条优先**。_rulesFetchHost 是刚成功领到
                // 房主规则的地址（通常是发现网 10.126.126.x），而战斗网虚拟 IP 的
                // TUN 偶发起不来——把它排前面等于白等一次 8 秒超时。两路都会试，
                // 顺序只影响首次成功率与延迟（2026-10-09 卡死事故的链路疑因）。
                var hosts = new List<string>();
                string proven = _rulesFetchHost;
                if (!string.IsNullOrEmpty(proven))
                    hosts.Add(proven);
                if (!string.IsNullOrEmpty(ConnectionCode.HostVirtualIp) &&
                    !hosts.Contains(ConnectionCode.HostVirtualIp))
                    hosts.Add(ConnectionCode.HostVirtualIp);

                // 上报链路第一行：区分「根本没发」与「发了但两路都不通」。
                Plugin.Logger.LogInfo(
                    $"[OnlineRuntime] 正在上报 mod 卡指纹表（{(table?.Count ?? 0)} 张涉及卡的定义）→ " +
                    $"[{string.Join(", ", hosts)}]（房号 {roomId ?? "<none>"}）");
                Exception lastError = null;
                foreach (string host in hosts)
                {
                    string url = "http://" + host + ":" + _config.Port +
                        "/sbfp?id=" + Uri.EscapeDataString(roomId ?? string.Empty) +
                        "&ver=" + Uri.EscapeDataString(ShadowbusBuildInfo.Version) +
                        "&files=" + Uri.EscapeDataString(payload);
                    var request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
                    request.Method = "GET";
                    request.Timeout = 8000;
                    request.ReadWriteTimeout = 8000;
                    try
                    {
                        using (var response = request.GetResponse())
                        using (var stream = response.GetResponseStream())
                        using (var reader = new System.IO.StreamReader(stream))
                        {
                            var body = Newtonsoft.Json.Linq.JObject.Parse(reader.ReadToEnd());
                            bool ok = body.Value<bool?>("ok") ?? false;
                            if (!ok)
                            {
                                reason = body.Value<string>("message") ?? "房主拒绝了本次卡组核对";
                                Plugin.Logger.LogWarning($"[OnlineRuntime] mod 卡指纹上报被拒: {reason}");
                                return false;
                            }
                            Plugin.Logger.LogInfo("[OnlineRuntime] mod 卡指纹上报成功且与房主一致（经 " + host + "）");
                            return true;
                        }
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                        Plugin.Logger.LogInfo(
                            $"[OnlineRuntime] 指纹上报经 {host} 未通（{ex.Message}），换下一路");
                    }
                }
                throw lastError ?? new InvalidOperationException("no fingerprint endpoint");
            }
            catch (Exception ex)
            {
                reason = "无法与房主核对 mod 卡数据（网络失败），已取消选卡。请重试。";
                Plugin.Logger.LogWarning("[OnlineRuntime] mod 卡指纹上报失败: " + ex.Message);
                return false;
            }
        }


        internal static PlayerDeck LocalBattleDeck => _localBattleDeck?.Clone();

        internal static bool CaptureLocalBattleDeck(int deckNo)
        {
            try
            {
                DeckData selected = null;
                foreach (DeckGroup group in DeckListUtility.DeckGroupDataBaseClone())
                {
                    if (group?.DeckDataList == null)
                        continue;
                    selected = group.DeckDataList.Find(deck =>
                        deck != null && deck.GetDeckID() == deckNo);
                    if (selected != null)
                        break;
                }

                DataMgr dataMgr = GameMgr.GetIns()?.GetDataMgr();
                IList<int> selectedCards = selected?.GetCardIdList();
                IList<int> fallbackCards = dataMgr?.GetCurrentDeckData();
                IList<int> currentCards = selectedCards ?? fallbackCards;
                if (currentCards == null || currentCards.Count == 0)
                {
                    Plugin.Logger.LogError(
                        $"[OnlineRuntime] 无法捕获卡组 {deckNo}：卡牌列表为空");
                    return false;
                }

                // 2026-10-10 新增：卡组**来源与长度**诊断。
                // 事故背景：回放实测发现有一侧下发的卡组只有 17 张（标准 40），
                // 而 `CardIdentityRegistry.Seed` 用 `target[i+1] = shuffledCards[i]`
                // 建「索引→身份」表 ⇒ 卡组少一张，索引表就少一格 ⇒
                // **索引 18..40 的身份完全未知** ⇒ 该侧暗置卡揭示时 `TryResolve`
                // 失败 ⇒ `EnforceResolvedIdentities` 清占位符 ⇒ 效果静默失败。
                // 主机日志已证实「客机上报的就是 17 张」（`已接受来自 … 的
                // InitRoomBattle：cards=17`）⇒ 截断在**客机侧的捕获**。
                // 这里把**两个来源各自的长度**都打出来，一份客机日志即可定案：
                //   selected 命中且 17  → 该 DeckData 自身就只有 17 张
                //   selected 未命中      → 用了兜底 GetCurrentDeckData()（可能是过期/局部数据）
                Plugin.Logger.LogInfo(
                    $"[OnlineRuntime] 卡组来源：deckNo={deckNo}, " +
                    $"selected={(selectedCards != null ? $"命中 DeckData({selectedCards.Count} 张)" : "未命中")}, " +
                    $"fallback=GetCurrentDeckData({(fallbackCards?.Count.ToString() ?? "null")} 张), " +
                    $"采用={(ReferenceEquals(currentCards, selectedCards) ? "selected" : "fallback")}, " +
                    $"cards={currentCards.Count}");
                if (currentCards.Count < 30)
                {
                    // 2026-10-17：这条只在「卡组被截断」时才有诊断价值（历史事故是
                    // 17/40，客机捕获时丢了牌）。自定义卡组格式允许少于 40 张，
                    // 那种情况下 `Seed` 建的索引表 1..N 本来就是完整的，不需要补任何东西
                    // —— 所以文案里明确写出「几时可忽略」，避免每次开局误报。
                    Plugin.Logger.LogWarning(
                        $"[OnlineRuntime] 捕获到的卡组只有 {currentCards.Count} 张（标准 40）——" +
                        "若这是自定义格式允许的张数则**可忽略**（索引表 1..N 完整）；" +
                        "若确实丢了牌，请把本行与「[CardIdentity] 已发放 …卡组」一起上报。");
                }

                int classId = selected?.GetDeckClassID() ?? dataMgr?.GetPlayerClassId() ?? 0;
                int subclassId = selected?.GetDeckSubClassID() ?? dataMgr?.GetPlayerSubClassId() ?? 10;
                int skinId = 0;
                string rotationId = selected?.MyRotationId;
                try
                {
                    skinId = selected != null
                        ? selected.GetSkinId(false)
                        : dataMgr?.GetPlayerSkinId() ?? 0;
                }
                catch
                {
                    skinId = dataMgr?.GetPlayerSkinId() ?? 0;
                }

                int charaId = dataMgr?.GetPlayerCharaId() ?? 0;
                if (skinId > 0)
                {
                    try
                    {
                        ClassCharacterMasterData chara = dataMgr?.GetCharaPrmBySkinId(skinId);
                        if (chara != null)
                            charaId = chara.chara_id;
                    }
                    catch
                    {
                    }
                }

                _localBattleDeck = new PlayerDeck
                {
                    ClanId = classId,
                    SubclassId = subclassId,
                    CharaId = charaId,
                    RotationId = rotationId ?? string.Empty,
                    CardIds = new List<int>(currentCards).ToArray(),
                    SkinId = skinId,
                    SleeveId = (int)(selected?.GetDeckSleeveID() ?? dataMgr?.GetPlayerSleeveId() ?? 0L)
                };

                // Room creation can happen before the battle CardMaster is
                // initialized. Deck capture happens later on the main thread,
                // so refresh the server reference here before matching uses it
                // to restore hidden spellboost-derived costs.
                CardMaster cardMaster = CardMaster.GetInstanceForBattle();
                if (cardMaster != null)
                    _server?.SetCardMaster(cardMaster);

                Plugin.Logger.LogInfo(
                    $"[OnlineRuntime] 已捕获本地对战卡组 {deckNo}：" +
                    $"class={classId}, subclass={subclassId}, cards={_localBattleDeck.CardIds.Length}");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError(
                    $"[OnlineRuntime] 捕获本地对战卡组 {deckNo} 失败：{ex}");
                return false;
            }
        }

        public static void Initialize(ServerConfig config)
        {
            if (_isInitialized)
                return;

            _config = config ?? throw new ArgumentNullException(nameof(config));
            _isInitialized = true;
            LoadPeerCache();
            Plugin.Logger.LogInfo("[OnlineRuntime] Socket.IO 运行时已初始化");
        }

        // —— 社区节点动态刷新（ruixuan.online 监控面板）——
        // 面板 API：/uptime/api/status-page/easytier（id→地址映射，名字含"可中转"）
        //          /uptime/api/status-page/heartbeat/easytier（实时心跳：状态/延迟）
        // 拉取成功 → TunnelManager.PreferredPeers（按延迟排序，最多 4 条）+ 落盘缓存；
        // 失败 → 读缓存（72h 内有效）；缓存也没有 → TunnelManager 内置池兜底。
        // （net46 无 ValueTuple，中间数据用私有类承载。）

        private sealed class MonitorInfo
        {
            public string Url;
            public string Name;
        }

        private sealed class NodeStat
        {
            public int Ping;
            public double UpRate;
        }

        private sealed class NodeCandidate
        {
            public string Url;
            public int Ping;
            public double UpRate;
        }

        private static string PeerCachePath =>
            System.IO.Path.Combine(BepInEx.Paths.GameRootPath, "Mods", "Online", "node_cache.json");

        /// <summary>协程包装：非阻塞拉取社区节点（最多等 2.5 秒），建房/进房前调用。
        /// 缓存未满 24h 时直接用缓存，不发起请求，避免拖慢建房。</summary>
        public static System.Collections.IEnumerator FetchCommunityPeersRoutine()
        {
            if (!_isInitialized)
                yield break;
            if (ApplyPeerCacheFallback(24) != null)
                yield break;
            var done = new System.Threading.ManualResetEventSlim(false);
            System.Collections.Generic.List<string> result = null;
            Exception error = null;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    result = FetchCommunityPeers();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    done.Set();
                }
            });

            DateTime deadline = DateTime.UtcNow.AddSeconds(2.5);
            while (!done.IsSet && DateTime.UtcNow < deadline)
                yield return null;

            if (!done.IsSet)
            {
                Plugin.Logger.LogDebug("[OnlineRuntime] 社区节点拉取超时，使用缓存/内置节点池");
                yield break;
            }
            if (result == null || result.Count == 0)
            {
                Plugin.Logger.LogDebug(
                    "[OnlineRuntime] 社区节点拉取失败" +
                    (error == null ? "" : ": " + error.Message) + "；使用缓存/内置节点池");
                yield break;
            }
            // 面板数据是远程输入：入库前必须过节点 URL 白名单，防止提权脚本注入。
            result = result.Where(TunnelManager.IsSafeNodeUrl).ToList();
            if (result.Count == 0)
            {
                Plugin.Logger.LogWarning("[OnlineRuntime] 社区节点全部未通过安全校验，忽略本次刷新");
                yield break;
            }
            TunnelManager.PreferredPeers = result;
            Plugin.Logger.LogInfo(
                "[OnlineRuntime] 社区节点已刷新（按延迟排序）: " + string.Join(", ", result));
        }

        /// <summary>后台线程执行：拉面板 API → 解析 → 排序 → 选优 → 写缓存。失败返回 null。</summary>
        private static System.Collections.Generic.List<string> FetchCommunityPeers()
        {
            string configJson = HttpGet("https://ruixuan.online/uptime/api/status-page/easytier", 8000);
            string heartbeatJson = HttpGet("https://ruixuan.online/uptime/api/status-page/heartbeat/easytier", 8000);
            if (string.IsNullOrEmpty(configJson) || string.IsNullOrEmpty(heartbeatJson))
                return ApplyPeerCacheFallback();

            var config = Newtonsoft.Json.Linq.JObject.Parse(configJson);
            var heartbeat = Newtonsoft.Json.Linq.JObject.Parse(heartbeatJson);

            // id → {url, name}
            var monitors = new System.Collections.Generic.Dictionary<int, MonitorInfo>();
            foreach (var group in config["publicGroupList"] ?? new Newtonsoft.Json.Linq.JArray())
            {
                foreach (var monitor in group["monitorList"] ?? new Newtonsoft.Json.Linq.JArray())
                {
                    int id = monitor.Value<int?>("id") ?? 0;
                    string name = monitor.Value<string>("name") ?? "";
                    if (id <= 0 || name.Length == 0)
                        continue;
                    var match = System.Text.RegularExpressions.Regex.Match(
                        name, "(tcp|udp|ws|wss)://[^\\s（(]+(:\\d+)?");
                    if (!match.Success)
                        continue;
                    monitors[id] = new MonitorInfo { Url = match.Value, Name = name };
                }
            }

            // id → (latestPing, upRate%)
            var stats = new System.Collections.Generic.Dictionary<int, NodeStat>();
            var heartbeatList = heartbeat["heartbeatList"] as Newtonsoft.Json.Linq.JObject;
            if (heartbeatList != null)
            {
                foreach (var property in heartbeatList.Properties())
                {
                    if (!int.TryParse(property.Name, out int id))
                        continue;
                    var entries = property.Value as Newtonsoft.Json.Linq.JArray;
                    if (entries == null || entries.Count == 0)
                        continue;
                    int up = 0;
                    foreach (var entry in entries)
                        if (entry.Value<int?>("status") == 1)
                            up++;
                    double rate = 100.0 * up / entries.Count;
                    int ping = entries.Last.Value<int?>("ping") ?? int.MaxValue;
                    int latest = entries.Last.Value<int?>("status") ?? 0;
                    stats[id] = new NodeStat
                    {
                        Ping = latest == 1 ? ping : int.MaxValue,
                        UpRate = rate
                    };
                }
            }

            // 可用 = 名字标"可中转"、无打码/非控制台条目、最新心跳健康、24h 在线率≥80%
            var candidates = new System.Collections.Generic.List<NodeCandidate>();
            foreach (var pair in monitors)
            {
                string name = pair.Value.Name;
                if (!name.Contains("可中转") ||
                    name.Contains("*") || name.Contains("[web]") || name.Contains("[后端]") ||
                    name.Contains("官网") || name.Contains("生成器") ||
                    name.Contains("uptime") || name.Contains("控制台"))
                    continue;
                if (!stats.TryGetValue(pair.Key, out NodeStat stat))
                    continue;
                if (stat.Ping == int.MaxValue || stat.UpRate < 80)
                    continue;
                candidates.Add(new NodeCandidate
                {
                    Url = pair.Value.Url,
                    Ping = stat.Ping,
                    UpRate = stat.UpRate
                });
            }

            var selected = candidates
                .OrderByDescending(c => c.UpRate)
                .ThenBy(c => c.Ping)
                .Select(c => c.Url)
                .Distinct()
                .Take(4)
                .ToList();
            if (selected.Count == 0)
                return ApplyPeerCacheFallback();

            // 落盘缓存（72h 内失败时可用）
            try
            {
                System.IO.Directory.CreateDirectory(
                    System.IO.Path.GetDirectoryName(PeerCachePath));
                System.IO.File.WriteAllText(PeerCachePath, Newtonsoft.Json.JsonConvert.SerializeObject(
                    new Newtonsoft.Json.Linq.JObject
                    {
                        ["fetchedUtc"] = DateTime.UtcNow.ToString("o"),
                        ["peers"] = new Newtonsoft.Json.Linq.JArray(selected)
                    }));
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogDebug("[OnlineRuntime] 节点缓存写入失败：" + ex.Message);
            }
            return selected;
        }

        /// <summary>读取缓存节点（默认 72h 内有效）；没有则返回 null（内置池兜底）。
        /// FetchCommunityPeersRoutine 用 24h 档判断缓存是否足够新鲜、跳过拉取。</summary>
        private static System.Collections.Generic.List<string> ApplyPeerCacheFallback(
            int maxAgeHours = 72)
        {
            try
            {
                if (!System.IO.File.Exists(PeerCachePath))
                    return null;
                if (System.IO.File.GetLastWriteTimeUtc(PeerCachePath) <
                    DateTime.UtcNow.AddHours(-maxAgeHours))
                    return null;
                var cache = Newtonsoft.Json.Linq.JObject.Parse(
                    System.IO.File.ReadAllText(PeerCachePath));
                var peers = cache["peers"]?.ToObject<System.Collections.Generic.List<string>>();
                if (peers != null && peers.Count > 0)
                {
                    // 缓存文件与远程输入同级对待：入库前过白名单。
                    peers = peers.Where(TunnelManager.IsSafeNodeUrl).ToList();
                    if (peers.Count == 0)
                    {
                        Plugin.Logger.LogDebug("[OnlineRuntime] 缓存节点全部未通过安全校验，丢弃");
                        return null;
                    }
                    TunnelManager.PreferredPeers = peers;
                    Plugin.Logger.LogInfo(
                        "[OnlineRuntime] 使用缓存的社区节点: " + string.Join(", ", peers));
                    return peers;
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogDebug("[OnlineRuntime] 节点缓存读取失败：" + ex.Message);
            }
            return null;
        }

        private static string HttpGet(string url, int timeoutMs)
        {
            try
            {
                var request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
                request.Method = "GET";
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = timeoutMs;
                using (var response = request.GetResponse())
                using (var stream = response.GetResponseStream())
                using (var reader = new System.IO.StreamReader(stream))
                    return reader.ReadToEnd();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>启动时读一次节点缓存（F9 等不拉网的同步路径也有动态节点可用）。</summary>
        private static void LoadPeerCache()
        {
            try
            {
                ApplyPeerCacheFallback();
            }
            catch
            {
            }
        }

        public static bool StartServer(RoomRules rules, P2PProfile profile)
        {
            if (!_isInitialized || _server != null)
            {
                LastError = "Socket.IO runtime is already running or not initialized";
                return false;
            }

            try
            {
                _server = new SocketIoServer(_config);

                // Pass CardMaster reference to server so it can populate base costs
                // for hidden card state changes (cost alterations during battle).
                // CardMaster is a singleton safe to call from the main thread.
                try
                {
                    CardMaster cardMaster = CardMaster.GetInstanceForBattle();
                    _server.SetCardMaster(cardMaster);
                }
                catch (Exception cmEx)
                {
                    Plugin.Logger.LogWarning(
                        $"[OnlineRuntime] CardMaster 不可用，费用变更将无法同步：{cmEx.Message}");
                }

                if (!_server.Start())
                {
                    LastError = "Unable to start Socket.IO listener";
                    _server.Dispose();
                    _server = null;
                    return false;
                }

                // 末位节点号：按当时最优会合节点选定（动态优先 → 内置池），
                // 编码进房号末位——客机凭同一末位连同一个节点，保证相遇。
                TunnelManager.SessionPrimaryPeer = null;
                int nodeSlot = 1;
                string chosenNode = null;
                if (TunnelManager.PreferredPeers != null)
                {
                    foreach (string peer in TunnelManager.PreferredPeers)
                    {
                        int s = TunnelManager.SlotOf(peer);
                        if (s >= 0)
                        {
                            nodeSlot = s;
                            chosenNode = TunnelManager.NodeSlots[s];
                            break;
                        }
                    }
                }
                if (chosenNode == null)
                {
                    foreach (string peer in TunnelManager.BuiltinPeers)
                    {
                        int s = TunnelManager.SlotOf(peer);
                        if (s >= 0)
                        {
                            nodeSlot = s;
                            chosenNode = TunnelManager.NodeSlots[s];
                            break;
                        }
                    }
                }
                string roomId = ConnectionCode.GenerateRoomId(nodeSlot);
                TunnelManager.SessionPrimaryPeer = chosenNode;
                string hostPlayerId = Guid.NewGuid().ToString("N").Substring(0, 16);
                GameRoom room = _server.Rooms.CreateRoom(roomId, hostPlayerId);
                room.Rules = NormalizeRoomRules(rules);
                CustomFormatContext.RoomFormatId = room.Rules.CustomFormatId;
                P2PProfile hostProfile = profile ?? CreateDefaultProfile();
                ApplyProfile(room.GetPlayer(hostPlayerId), hostProfile);

                // 动态种子：每房 CSPRNG 随机密钥，绝不入包体、不从房号派生；
                // 客机凭 6 位房号经发现网向本机服务器限速领取。战斗网名由房号确定。
                string networkName = ConnectionCode.RoomNetworkName(roomId);
                string networkSecret = ConnectionCode.RandomToken(ConnectionCode.NetworkSecretLength);
                _server.RegisterRoomAccess(roomId, networkName, networkSecret);
                if (!TunnelManager.StartHostSession(networkName, networkSecret, _config.Port, out string tunnelError))
                {
                    LastError = tunnelError;
                    _server.Rooms.RemoveRoom(roomId);
                    _server.PurgeRoomState(roomId);
                    _server.Dispose();
                    _server = null;
                    // 别把这次选的赛制留在上下文里：否则失败后本地卡组列表仍按它校验。
                    CustomFormatContext.RoomFormatId = CustomFormats.UnlimitedId;
                    Plugin.Logger.LogError($"[OnlineRuntime] 房间创建失败（虚拟网）: {tunnelError}");
                    return false;
                }

                // 房主自己的客户端走 127.0.0.1 连本机服务器——对局绝不依赖虚拟网
                // （UAC 慢、EasyTier 失败、同机测试清场都不影响房主）。虚拟网只为客机存在。
                SocketIoUrl = BuildSocketIoUrl("127.0.0.1", _server.Port);
                CurrentRoomInfo = CreateRoomInfo(room, roomId);
                RoomConnectController hostController = RoomBase.ConnectController;
                if (hostController != null)
                    hostController.DisplayRoomID = roomId;
                LastJoinSuccess = null;
                LastError = null;
                IsEnabled = true;
                ResetDeckFingerprints();

                // IPv6 直连：探测本机全球 IPv6（路由器开启 IPv6 后才有），合成
                // 「房号@地址」并自动复制——房主整串发给朋友即可，客机整串粘贴。
                HostDirectEndpoints = TunnelManager.ProbeGlobalIpv6Addresses();
                string combined = CombinedRoomCode;
                try
                {
                    if (!string.IsNullOrEmpty(combined))
                        UnityEngine.GUIUtility.systemCopyBuffer = combined;
                }
                catch (Exception clipboardEx)
                {
                    Plugin.Logger.LogDebug("[OnlineRuntime] 剪贴板不可用：" + clipboardEx.Message);
                }
                Plugin.Logger.LogInfo(
                    HostDirectEndpoints.Count > 0
                        ? $"[OnlineRuntime] IPv6 直连就绪（{HostDirectEndpoints.Count} 个地址），合成码已复制：{combined}"
                        : "[OnlineRuntime] 本机无全球 IPv6，合成码退化为纯房号");

                Plugin.Logger.LogInfo($"[OnlineRuntime] 对战室已创建：{roomId}（网 {networkName}）");
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Plugin.Logger.LogError($"[OnlineRuntime] Socket.IO 房间创建失败：{ex.Message}");
                StopServer();
                return false;
            }
        }

        public static void StopServer()
        {
            try
            {
                _server?.Dispose();
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[OnlineRuntime] 停止 Socket.IO 服务器时出错：{ex.Message}");
            }
            finally
            {
                _server = null;
                SocketIoUrl = null;
                CurrentRoomInfo = null;
                LastJoinSuccess = null;
                IsEnabled = false;
                _localBattleDeck = null;
                CustomFormatContext.RoomFormatId = CustomFormats.UnlimitedId;
                HostDirectEndpoints = new System.Collections.Generic.List<string>();
                TunnelManager.SessionPrimaryPeer = null;
                ResetDeckFingerprints();
            }
        }

        public static void Disconnect()
        {
            if (!IsServerRunning)
            {
                SocketIoUrl = null;
                CurrentRoomInfo = null;
                LastJoinSuccess = null;
                IsEnabled = false;
                _localBattleDeck = null;
                CustomFormatContext.RoomFormatId = CustomFormats.UnlimitedId;
                ResetDeckFingerprints();
            }
        }

        public static void Shutdown()
        {
            StopServer();
            Disconnect();
            _isInitialized = false;
        }

        private static RoomInfoMessage CreateRoomInfo(GameRoom room, string code)
        {
            return new RoomInfoMessage
            {
                RoomId = room.RoomId,
                RoomCode = code,
                BattleId = room.RoomId,
                HostPlayerId = room.HostPlayerId,
                State = room.State.ToString(),
                Rules = room.Rules,
                Players = room.GetPlayers().ConvertAll(ToPlayerInfo)
            };
        }

        /// <summary>
        /// 房号入房第一阶段：校验 + 启动客机提权脚本（立即返回，不阻塞主线程）。
        /// 协程随后轮询 <see cref="IsGuestTunnelReady"/>，就绪后调用 <see cref="CompleteGuestJoin"/>。
        /// </summary>
        public static bool BeginGuestJoin(string roomCode, out string error)
        {
            error = null;
            if (!_isInitialized || string.IsNullOrWhiteSpace(roomCode))
            {
                error = "Room code is empty or runtime is not initialized";
                return false;
            }

            string trimmed = roomCode.Trim();
            System.Collections.Generic.List<string> directEndpoints = null;
            System.Collections.Generic.List<string> hostPeers = null;
            if (trimmed.IndexOf('@') >= 0 || trimmed.IndexOf('#') >= 0 ||
                trimmed.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("udp://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            {
                // F9 窗口等直接传整串合成码的路径。
                if (!TryParseCombinedRoomCode(trimmed, out string parsedId, out directEndpoints, out hostPeers, out string parseError))
                {
                    error = parseError;
                    Plugin.Logger.LogWarning("[OnlineRuntime] " + error);
                    return false;
                }
                trimmed = parsedId;
                _stagedGuestRoomId = null;
                _stagedGuestDirectEndpoints = null;
                _stagedHostPeers = null;
            }
            else
            {
                if (!ConnectionCode.IsValidRoomId(trimmed))
                {
                    error = "房号格式不正确：请输入 6 位数字对战室 ID";
                    Plugin.Logger.LogWarning("[OnlineRuntime] " + error);
                    return false;
                }
                // 粘贴合成码时暂存的上下文在这里消费（游戏 OK 后只回传 6 位房号）。
                // 只认房号一致的暂存：不匹配就丢弃，绝不拿 A 房的直连/节点连 B 房。
                if (string.Equals(_stagedGuestRoomId, trimmed, StringComparison.Ordinal))
                {
                    directEndpoints = _stagedGuestDirectEndpoints;
                    hostPeers = _stagedHostPeers;
                }
                _stagedGuestRoomId = null;
                _stagedGuestDirectEndpoints = null;
                _stagedHostPeers = null;
                // 房号末位 = 双方共同的会合节点位：客机把该节点排在最前，
                // 与房主（建房时按同一末位选定）必然落在同一会合点。
                char lastDigit = trimmed[trimmed.Length - 1];
                if (char.IsDigit(lastDigit))
                {
                    string codeNode = TunnelManager.NodeSlots[lastDigit - '0'];
                    if (hostPeers == null)
                        hostPeers = new System.Collections.Generic.List<string>();
                    if (!hostPeers.Contains(codeNode))
                        hostPeers.Insert(0, codeNode);
                }
            }

            bool sessionStarted = TunnelManager.StartGuestSession(
                trimmed, _config.Port, directEndpoints, hostPeers, out string tunnelError);
            _stagedGuestDirectEndpoints = null;
            _stagedHostPeers = null;
            if (!sessionStarted)
            {
                error = tunnelError;
                Plugin.Logger.LogError($"[OnlineRuntime] 加入房间 {trimmed} 失败（虚拟网）: {tunnelError}");
                return false;
            }

            _pendingGuestRoomId = trimmed;
            _guestJoinStartedUtc = DateTime.UtcNow;
            if (directEndpoints != null && directEndpoints.Count > 0)
                Plugin.Logger.LogInfo(
                    $"[OnlineRuntime] IPv6 直连优先（{directEndpoints.Count} 个地址），发现网兜底");
            if (hostPeers != null && hostPeers.Count > 0)
                Plugin.Logger.LogInfo(
                    $"[OnlineRuntime] 沿用房主会合节点（{hostPeers.Count} 条），保证相遇");
            Plugin.Logger.LogInfo($"[OnlineRuntime] 对战室 {trimmed} 加入流程已启动（等待虚拟网就绪）");
            return true;
        }

        /// <summary>
        /// 取消/放弃一次客机加入：清掉待处理的房号与直连上下文。在进房协程超时、
        /// 提权脚本失败、装配失败等路径上调用——否则残留的 _pendingGuestRoomId 会让
        /// 下一次 IsGuestTunnelReady 逻辑带着旧上下文判断。
        /// </summary>
        public static void CancelGuestJoin()
        {
            _pendingGuestRoomId = null;
            _stagedGuestRoomId = null;
            _stagedGuestDirectEndpoints = null;
            _stagedHostPeers = null;
            _rulesFetch = null;
            _rulesFetchHost = null;
        }

        /// <summary>后台规则领取任务：/sbrules 重试循环在线程池跑，协程每帧轮询。</summary>
        private static volatile System.Threading.Tasks.Task<RoomRules> _rulesFetch;

        /// <summary>规则领取最终成功所用的主机地址（发现网 IP 或战斗网虚拟 IP）。</summary>
        private static volatile string _rulesFetchHost;

        /// <summary>
        /// 进入规则领取阶段。领取（含最长 ~70s 的重试）放在后台线程——
        /// CompleteGuestJoin 由 Unity 协程在主线程调用，直接同步重试会把
        /// 游戏整帧冻住（2026-10-08 审计发现，此前曾在主线程 Thread.Sleep）。
        /// </summary>
        public static void BeginGuestRulesFetch()
        {
            if (_rulesFetch != null)
                return;
            string roomId = _pendingGuestRoomId;
            if (string.IsNullOrEmpty(roomId))
                return;
            // 发现网 IP：凭证就是从它拿的（会话日志 credential received from X），
            // 是一条"已验证可用"的路径；战斗网虚拟 IP 仍作为主选，两者交替重试。
            string lobbyIp = TunnelManager.SessionHostLobbyIp();
            _rulesFetchHost = null;
            _rulesFetch = System.Threading.Tasks.Task.Run(() => FetchRoomRules(roomId, lobbyIp));
        }

        /// <summary>规则领取是否仍在后台进行（协程轮询用）。</summary>
        public static bool GuestRulesFetchPending
        {
            get
            {
                var task = _rulesFetch;
                return task != null && !task.IsCompleted;
            }
        }

        /// <summary>客机战斗网虚拟 IP 是否已就绪（提权脚本完成全部入网步骤的标志）。</summary>
        public static bool IsGuestTunnelReady()
        {
            return !string.IsNullOrEmpty(_pendingGuestRoomId) &&
                TunnelManager.SessionBattleStarted() &&
                TunnelManager.IsVirtualIpPresent(ConnectionCode.GuestVirtualIp);
        }

        /// <summary>客机加入第二阶段：虚拟网就绪后装配房间状态（沿用 pending 房号）。</summary>
        public static bool CompleteGuestJoin()
        {
            string numericRoomId = _pendingGuestRoomId;
            if (string.IsNullOrEmpty(numericRoomId))
                return false;
            _pendingGuestRoomId = null;
            Plugin.Logger.LogInfo(
                $"[OnlineRuntime] 虚拟网就绪，耗时 {(DateTime.UtcNow - _guestJoinStartedUtc).TotalSeconds:F1}s");

            // 战斗网内房主虚拟 IP 固定；客机先向房主领取本房规则快照（含房主
            // 赛制的名字与内容指纹）。领取失败直接终止加入——静默退回默认赛制
            // 会让双方数值不一致，比进不了房更糟。
            RoomRules fetchedRules;
            var pendingFetch = _rulesFetch;
            if (pendingFetch != null)
            {
                // 协程路径：GuestRulesFetchPending 变 false（完成）后进来。
                fetchedRules = pendingFetch.Status == System.Threading.Tasks.TaskStatus.RanToCompletion
                    ? pendingFetch.Result
                    : null;
                _rulesFetch = null;
            }
            else
            {
                // F9 同步调试路径：没有预启动的后台领取，就地阻塞重试。
                fetchedRules = FetchRoomRules(numericRoomId, TunnelManager.SessionHostLobbyIp());
            }
            if (fetchedRules == null)
            {
                LastError = "无法从房主获取赛制规则（战斗数值将不一致，已取消加入）。请重试。";
                Plugin.Logger.LogError($"[OnlineRuntime] {LastError}");
                return false;
            }
            RoomRules endpointRules = fetchedRules;
            string roomFormatId = string.IsNullOrWhiteSpace(endpointRules.CustomFormatId)
                ? CustomFormats.UnlimitedId
                : endpointRules.CustomFormatId;

            // 联机赛制以本地文件为最高权威：不安装房主快照，而是核对本地
            // Mods/Format 的同名定义——①本地必须有同名赛制（名字一致）；
            // ②内容指纹必须与房主一致（同一版本）。任一不满足都弹窗拒绝，
            // 否则双方会用不同的规则数值打一场“同名不同实”的对局。
            if (!CustomFormats.TryGet(roomFormatId, out CustomFormatDefinition localDefinition))
            {
                LastError = $"房主使用赛制「{endpointRules.CustomFormat?.DisplayName ?? roomFormatId}」，" +
                    "你本地没有该赛制文件（Mods\\Format），已取消加入。请先向房主索取该赛制的 JSON 文件。";
                Plugin.Logger.LogError($"[OnlineRuntime] {LastError}");
                return false;
            }
            string hostFingerprint = endpointRules.CustomFormatFingerprint;
            if (!string.IsNullOrEmpty(hostFingerprint) &&
                !string.Equals(
                    hostFingerprint,
                    CustomFormats.Fingerprint(localDefinition),
                    StringComparison.OrdinalIgnoreCase))
            {
                LastError = $"赛制「{localDefinition.DisplayName}」与房主的版本内容不一致" +
                    "（你的 Mods\\Format 文件可能较旧或被修改），已取消加入。请与房主核对同名赛制文件。";
                Plugin.Logger.LogError($"[OnlineRuntime] {LastError}");
                return false;
            }
            CustomFormatContext.RoomFormatId = roomFormatId;
            Plugin.Logger.LogInfo(
                $"[OnlineRuntime] 客机赛制上下文已切换：{roomFormatId} " +
                $"({localDefinition.DisplayName})，内容指纹与房主一致");

            // WebSocket 跟随规则领取实际走通的那条路（战斗网虚拟 IP 或发现网 IP）：
            // 战斗网会合失败而发现网可用时，整局仍然可打（2026-10-08 19:42 局教训）。
            string onlineHost = string.IsNullOrEmpty(_rulesFetchHost)
                ? ConnectionCode.HostVirtualIp
                : _rulesFetchHost;
            SocketIoUrl = BuildSocketIoUrl(onlineHost, _config.Port);
            var players = new System.Collections.Generic.List<PlayerInfo>
            {
                new PlayerInfo { PlayerId = "host", Name = "房主", IsHost = true }
            };

            LastJoinSuccess = new JoinSuccessResponse
            {
                RoomId = numericRoomId,
                RoomCode = numericRoomId,
                BattleId = numericRoomId,
                HostPlayerId = "host",
                Rules = endpointRules,
                Players = players
            };
            CurrentRoomInfo = new RoomInfoMessage
            {
                RoomId = numericRoomId,
                RoomCode = numericRoomId,
                BattleId = numericRoomId,
                HostPlayerId = "host",
                State = RoomState.Waiting.ToString(),
                Rules = endpointRules,
                Players = LastJoinSuccess.Players
            };
            RoomConnectController controller = RoomBase.ConnectController;
            if (controller != null)
            {
                controller.RoomID = numericRoomId;
                controller.DisplayRoomID = numericRoomId;
            }
            LastError = null;
            IsEnabled = true;
            ResetDeckFingerprints();

            Plugin.Logger.LogInfo($"[OnlineRuntime] 对战室 {numericRoomId} 已就绪：ws://{SocketIoUrl}");
            return true;
        }

        /// <summary>
        /// 从房主服务器拉取房间规则快照（/sbrules，含赛制名与内容指纹）。
        /// 失败返回 null，调用方会终止加入而不是退回默认赛制。
        /// 带重试窗口：战斗网两台 EasyTier 实例经会合点再组一次网需要时间
        /// （实测发现网中继 ~11s 才通，战斗网更慢；2026-10-08 实测 TUN 就绪后
        /// 立刻单次领取、5s 超时即否决整局，而主机根本没收到请求=路径未通）。
        /// </summary>
        private static RoomRules FetchRoomRules(string roomId, string lobbyHostIp)
        {
            // 双路尝试：战斗网虚拟 IP（主选）与发现网 IP（凭证路径，已验证可用）
            // 交替重试——战斗网两台实例会合慢时（2026-10-08 19:42 局实测 70s 未会合），
            // 规则领取不再被它绑架。成功所用地址记入 _rulesFetchHost，WebSocket 跟随。
            var hosts = new List<string>();
            if (!string.IsNullOrEmpty(lobbyHostIp))
                hosts.Add(lobbyHostIp);
            hosts.Add(ConnectionCode.HostVirtualIp);
            // 2026-10-10 实测（房间 971461）：客机隧道成形耗时 **107s**，而旧窗口
            // 10 次 ×(8s 超时+1.5s 间隔)≈95s 先耗尽 → 报「无法从房主获取赛制规则」
            // 中止加入，其实虚拟网再等几秒就通了。窗口放宽到 18 次（≈170s，仍 <
            // 进房总上限 3 分钟），覆盖「隧道慢成形」这种正常但偏慢的情况。
            const int MaxAttempts = 18;
            for (int attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                string host = hosts[(attempt - 1) % hosts.Count];
                string url = "http://" + host + ":" + _config.Port +
                    "/sbrules?id=" + Uri.EscapeDataString(roomId ?? string.Empty);
                try
                {
                    var request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
                    request.Method = "GET";
                    request.Timeout = 8000;
                    request.ReadWriteTimeout = 8000;
                    using (var response = request.GetResponse())
                    using (var stream = response.GetResponseStream())
                    using (var reader = new System.IO.StreamReader(stream))
                    {
                        var envelope = Newtonsoft.Json.Linq.JObject.Parse(reader.ReadToEnd());
                        RoomRules rules = envelope["rules"]?.ToObject<RoomRules>();
                        if (rules != null)
                        {
                            // 迟到的旧局结果守卫：加入已被取消或已换房时，
                            // 绝不能用上一局房主的地址覆盖 _rulesFetchHost——
                            // 否则下一局的 websocket 会连到错误的服务器。
                            if (!string.Equals(_pendingGuestRoomId, roomId, StringComparison.Ordinal))
                            {
                                Plugin.Logger.LogInfo(
                                    "[OnlineRuntime] 丢弃上一局的规则领取结果（加入已取消或已换房）");
                                return null;
                            }
                            _rulesFetchHost = host;
                            Plugin.Logger.LogInfo(
                                "[OnlineRuntime] 客机已领取房主规则（经 " + host + "）：" +
                                $"赛制 {rules.CustomFormatId} " +
                                $"({rules.CustomFormat?.DisplayName ?? "<unknown>"})" +
                                (attempt > 1 ? $"（第 {attempt} 次尝试成功）" : string.Empty));
                        }
                        return rules;
                    }
                }
                catch (Exception ex)
                {
                    if (attempt == 1 || attempt % 4 == 0)
                        Plugin.Logger.LogInfo(
                            $"[OnlineRuntime] {host} 尚未可达，继续重试（{attempt}/{MaxAttempts}）：{ex.Message}");
                    if (attempt < MaxAttempts)
                        System.Threading.Thread.Sleep(1500);
                }
            }
            Plugin.Logger.LogWarning(
                "[OnlineRuntime] 领取房主规则失败（将中止加入）：战斗网与发现网在重试窗口内都未通向房主");
            return null;
        }

        private static string BuildSocketIoUrl(string address, int port)
        {
            string host = string.IsNullOrWhiteSpace(address) ? "127.0.0.1" : address;
            string path = _config?.SocketPath;
            if (string.IsNullOrWhiteSpace(path))
                path = "/socket.io/";
            if (!path.StartsWith("/", StringComparison.Ordinal))
                path = "/" + path;
            if (!path.EndsWith("/", StringComparison.Ordinal))
                path += "/";
            return $"{host}:{port}{path}";
        }

        private static P2PProfile CreateDefaultProfile()
        {
            try
            {
                return ProfileOfflineData.CreateP2PProfile();
            }
            catch
            {
                return new P2PProfile
                {
                    ViewerId = ProfileOfflineData.GetOrCreateViewerId(),
                    UserName = "Player",
                    CountryCode = string.Empty
                };
            }
        }

        private static void ApplyProfile(GamePlayer player, P2PProfile profile)
        {
            if (player == null || profile == null)
                return;
            player.Name = string.IsNullOrEmpty(profile.UserName) ? "Player" : profile.UserName;
            player.ViewerId = profile.ViewerId;
            player.Rank = profile.Rank;
            player.BattlePoint = profile.BattlePoint;
            player.MasterPoint = profile.MasterPoint;
            player.DegreeId = profile.DegreeId;
            player.EmblemId = profile.EmblemId;
            player.CountryCode = profile.CountryCode ?? string.Empty;
            player.IsOfficial = profile.IsOfficial;
        }

        private static RoomRules NormalizeRoomRules(RoomRules rules)
        {
            rules = rules ?? new RoomRules();
            // 本地文件最高优先级：建房规则里的赛制一律解析成本地 Mods/Format
            // 当前的定义（不信任旧快照），并计算内容指纹随 /sbrules 下发，
            // 客机用它核对双方本地文件是否同一版本。
            string formatId = rules.CustomFormat?.Id;
            if (string.IsNullOrWhiteSpace(formatId))
                formatId = rules.DeckRules?.FormatId;
            if (string.IsNullOrWhiteSpace(formatId))
                formatId = CustomFormats.UnlimitedId;
            CustomFormatDefinition definition = CustomFormats.Get(formatId).Clone();
            rules.CustomFormat = definition;
            rules.CustomFormatFingerprint = CustomFormats.Fingerprint(definition);
            rules.DeckRules = rules.DeckRules ?? new DeckRules();
            rules.DeckRules.FormatId = definition.Id;
            rules.DeckFormat = Data.FormatConvertApi(Format.Unlimited);
            return rules;
        }

        private static PlayerInfo ToPlayerInfo(GamePlayer player)
        {
            return new PlayerInfo
            {
                PlayerId = player.PlayerId,
                Name = string.IsNullOrEmpty(player.Name) ? "Player" : player.Name,
                ViewerId = player.ViewerId,
                Rank = player.Rank,
                BattlePoint = player.BattlePoint,
                MasterPoint = player.MasterPoint,
                DegreeId = player.DegreeId,
                EmblemId = player.EmblemId,
                CountryCode = player.CountryCode ?? string.Empty,
                IsOfficial = player.IsOfficial,
                IsHost = player.IsHost,
                IsReady = player.IsReady
            };
        }
    }
}
