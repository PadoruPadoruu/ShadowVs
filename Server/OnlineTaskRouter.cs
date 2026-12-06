using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cute;
using LitJson;
using Shadowbus.Server.Network;
using Shadowbus.Server.Room;
using UnityEngine;
using Wizard;

namespace Shadowbus.Server
{
    /// <summary>
    /// Converts the game's HTTP room tasks into requests handled by the local
    /// room protocol, then supplies responses in the original API shape.
    /// </summary>
    public static class OnlineTaskRouter
    {
        public static bool CanHandle(NetworkTask task)
        {
            if (task == null)
                return false;
            string taskType = task.GetType().Name;
            return (OnlineRuntime.IsEnabled &&
                    (IsRoomBattleDoMatchingTask(taskType) ||
                     task is RoomBattleFinishTask || task is OpenRoomInitilizeRoomBattle)) ||
                   taskType == "OpenRoomBattleCreateRoomTask" ||
                   taskType == "OpenRoomBattleEnterRoomTask" ||
                   taskType == "OpenRoomBattleCloseRoomTask" ||
                   taskType == "OpenRoomBattleLeaveRoomTask" ||
                   (OnlineRuntime.IsEnabled &&
                    (taskType.StartsWith("OpenRoomBattleSetDeckTask", StringComparison.Ordinal) ||
                     taskType == "OpenRoomBattleChooseDeckTask"));
        }

        /// <summary>
        /// 入口等待上一笔请求收尾的**有上限**版本。
        ///
        /// 原版只有它自己的 Connect 协程会清 <c>isConnect</c>，而全程序集里只有插件
        /// 会把它置 true。任何一条路径带异常退出（真实请求那条路到处都是 throw），
        /// 协程死掉、末尾的 <c>isConnect = false</c> 就不执行，标志永远留着 true——
        /// 之后**每一个**任务都卡在这里的 <c>while (isConnect) yield return 0;</c> 上，
        /// 表现就是「游戏卡死」：进程在跑帧、窗口能点，但什么都不再发生。
        /// <see cref="FakeConnect"/> 里的同名逻辑早已改成 3 秒上限，房间任务这条路
        /// 此前漏改，仍是**无上限**死等——2026-10-09 卡死事故的疑因之一。
        /// </summary>
        private const float NetworkBusyTimeoutSeconds = 3f;

        public static IEnumerator Process(NetworkManager networkManager, NetworkTask task)
        {
            float deadline = Time.realtimeSinceStartup + NetworkBusyTimeoutSeconds;
            while (networkManager.isConnect && Time.realtimeSinceStartup < deadline)
                yield return 0;
            if (networkManager.isConnect)
            {
                Plugin.Logger.LogWarning(
                    $"[OnlineTaskRouter] 网络忙碌标志在最后一次请求开始 {NetworkBusyTimeoutSeconds:F0}s 后" +
                    $"仍未清除（可能有请求在清除前就中断了）；现将其清除，让 " +
                    $"'{task.GetType().Name}' 能继续执行，而不是卡死整个游戏。");
                networkManager.isConnect = false;
            }

            networkManager.isConnect = true;
            networkManager.isTimeOut = false;
            networkManager.isError = false;

            IEnumerator handler;
            string taskTypeName = task.GetType().Name;
            if (OnlineRuntime.IsEnabled && IsRoomBattleDoMatchingTask(taskTypeName))
            {
                handler = ProcessRoomBattleDoMatching(task);
            }
            else if (OnlineRuntime.IsEnabled && task is RoomBattleFinishTask)
            {
                handler = ProcessRoomBattleFinish(task);
            }
            else if (OnlineRuntime.IsEnabled && task is OpenRoomInitilizeRoomBattle)
            {
                handler = ProcessRoomBattleInitialize(task);
            }
            else
            {
                switch (taskTypeName)
                {
                    case "OpenRoomBattleCreateRoomTask":
                        handler = ProcessCreateRoom(task);
                        break;
                    case "OpenRoomBattleEnterRoomTask":
                        handler = ProcessEnterRoom(task);
                        break;
                    case "OpenRoomBattleCloseRoomTask":
                        handler = ProcessCloseRoom(task);
                        break;
                    case "OpenRoomBattleLeaveRoomTask":
                        handler = ProcessLeaveRoom(task);
                        break;
                    case "OpenRoomBattleChooseDeckTask":
                        handler = ProcessChooseDeck(task);
                        break;
                    default:
                        if (taskTypeName.StartsWith(
                            "OpenRoomBattleSetDeckTask",
                            StringComparison.Ordinal))
                        {
                            handler = ProcessSetDeck(task);
                        }
                        else
                        {
                            FailTask(task, "UNSUPPORTED_ROOM_TASK", "Unsupported room task");
                            handler = EmptyCoroutine();
                        }
                        break;
                }
            }

            bool failed = false;
            Exception failure = null;
            // 整个驱动循环包进 try/finally：处理协程抛异常时（嵌套的 handler 里任何
            // 未捕获异常）也必须把 isConnect / lastRequestTask / loading 收干净，
            // 否则 isConnect 会永久留 true，后续每个任务都卡在入口的死等上。
            try
            {
                while (true)
                {
                    bool hasNext = false;
                    object current = null;
                    try
                    {
                        hasNext = handler.MoveNext();
                        if (hasNext)
                            current = handler.Current;
                    }
                    catch (Exception ex)
                    {
                        failed = true;
                        failure = ex;
                    }

                    if (failed || !hasNext)
                        break;
                    yield return current;
                }

                if (failed)
                {
                    Plugin.Logger.LogError($"[OnlineTaskRouter] {task.GetType().Name} 失败：{failure}");
                    FailTask(task, "ROOM_TASK_ERROR", failure.Message);
                }
            }
            finally
            {
                if (networkManager.NetworkUI != null)
                    networkManager.NetworkUI.StopLoading();
                networkManager.ClearLastRequestTask();
                networkManager.isConnect = false;
            }
        }

        private static IEnumerator ProcessCreateRoom(NetworkTask task)
        {
            Plugin.Logger.LogInfo("[OnlineTaskRouter] 正在创建房主房间");
            // 动态刷新社区节点（最多等 5 秒，失败自动落缓存/内置池）。
            yield return OnlineRuntime.FetchCommunityPeersRoutine();
            // 开房核对第一步：所选赛制必须在本地 Mods/Format 真实存在
            //（本地文件最高权威，未知 id 在这里就拒绝，不静默退回无限赛制）。
            if (!CustomFormats.TryGet(CustomRoomFormatSelection.SelectedFormatId, out _))
            {
                FailTask(task, "FORMAT_NOT_FOUND",
                    $"所选赛制（{CustomRoomFormatSelection.SelectedFormatId}）的本地文件不存在" +
                    "（Mods\\Format），无法创建房间。");
                yield break;
            }
            RoomRules rules = ReadRoomRules(task.Params);
            CustomRoomFormatSelection.EndSelectionSession();
            Plugin.Logger.LogInfo(
                $"[OnlineTaskRouter] 房主自定义赛制：{rules.CustomFormatId} " +
                $"({rules.CustomFormat?.DisplayName ?? "<unknown>"})");
            if (!OnlineRuntime.StartServer(rules, null))
            {
                FailTask(task, "ROOM_CREATE_FAILED", OnlineRuntime.LastError ?? "Unable to create room");
                yield break;
            }

            string roomCode = OnlineRuntime.RoomCode;
            RoomInfoMessage room = OnlineRuntime.CurrentRoomInfo;
            JsonData data = CreateSuccessEnvelope();
            data["data"]["room_id"] = room?.RoomId ?? roomCode;
            // 对战室 ID 只显示 8 位短房间号；可加入的完整房间码在创建弹窗/剪贴板/F9 窗口。
            data["data"]["display_room_id"] = room?.RoomId ?? roomCode;
            data["data"]["battle_id"] = room?.BattleId ?? room?.RoomId ?? roomCode;
            data["data"]["is_invitation_user"] = false;
            data["data"]["is_enabled_all_card"] = false;
            data["data"]["battle_type"] = room?.Rules?.BattleType ?? 3;
            data["data"]["deck_format"] = Data.FormatConvertApi(Format.Unlimited);
            data["data"]["battle_rule"] = room?.Rules?.BattleRule ?? 1;
            data["data"]["two_pick_type"] = room?.Rules?.TwoPickType ?? 0;
            data["data"]["is_deck_confirmable"] = room?.Rules?.IsDeckConfirmable == true ? 1 : 0;
            data["data"]["node_server_url"] = BuildNodeServerUrl();
            Plugin.Logger.LogInfo($"[OnlineTaskRouter] 房主 node_server_url：{BuildNodeServerUrl()}");

            CompleteTask(task, data);
            Plugin.Logger.LogInfo($"[OnlineTaskRouter] 房主房间已就绪：{roomCode}");
            yield break;
        }

        private static IEnumerator ProcessRoomBattleDoMatching(NetworkTask task)
        {
            RoomInfoMessage room = OnlineRuntime.CurrentRoomInfo;
            if (!OnlineRuntime.IsEnabled || room == null)
            {
                FailTask(task, "ROOM_MATCHING_FAILED", "The current Socket.IO room is unavailable");
                yield break;
            }

            bool isHost = OnlineRuntime.IsServerRunning;
            int deckNo = ReadInt(task.Params, "deck_no", 0);
            if (!OnlineRuntime.CaptureLocalBattleDeck(deckNo))
            {
                FailTask(task, "ROOM_MATCHING_FAILED",
                    "The selected local deck could not be captured for online battle");
                yield break;
            }

            // 普通对战房选卡组只走 socket 通知（DeckSelect/DeckConfirm，消息体
            // 不带卡组数据），不发 HTTP SetDeck 任务——开战前唯一带卡组号的
            // HTTP 时机就是这里的 DoMatching。赛制校验和 mod 卡指纹上报都挂
            // 在这一步，双方各自执行，早于 InitRoomBattle/开战终检。
            if (!ValidateLocalDeck(deckNo, out DeckData _, out string deckReason))
            {
                FailTask(task, "DECK_FORMAT_INVALID", deckReason ?? "Deck does not satisfy the room format");
                yield break;
            }
            PlayerDeck capturedDeck = OnlineRuntime.LocalBattleDeck;
            if (!ReportDeckModFingerprints(capturedDeck?.CardIds, out string fingerprintReason))
            {
                FailTask(task, "MOD_CARD_MISMATCH", fingerprintReason ?? "mod 卡数据核对失败");
                yield break;
            }

            int matchingState = isHost ? 3007 : 3004;
            string battleId = room.BattleId ?? room.RoomId;
            int cardMasterId = GetCurrentCardMasterId();

            JsonData response = CreateSuccessEnvelope();
            JsonData body = response["data"];
            body["matching_state"] = matchingState;
            body["battle_state"] = 0;
            body["battle_id"] = battleId ?? string.Empty;
            body["card_master_id"] = cardMasterId;

            CompleteTask(task, response);
            Plugin.Logger.LogInfo(
                $"[OnlineTaskRouter] 本地房间匹配响应：role={(isHost ? "host" : "guest")}, " +
                $"matching_state={matchingState}, battle_state=0, battle_id={battleId}, " +
                $"card_master_id={cardMasterId}");
            yield break;
        }

        private static IEnumerator ProcessRoomBattleFinish(NetworkTask task)
        {
            NetworkBattleManagerBase battle = BattleManagerBase.GetIns() as NetworkBattleManagerBase;
            if (battle == null)
            {
                FailTask(task, "ROOM_FINISH_FAILED", "The network battle result is unavailable");
                yield break;
            }

            // The request's battle_result only checks leader death, so a retiring
            // player may still report a win. Preserve the received Socket verdict.
            NetworkBattleReceiver.RESULT_CODE socketResult = battle.JudgeResultReceiveCode;
            int battleResult = GetRoomBattleResult(socketResult);
            JsonData response = CreateSuccessEnvelope();
            response["data"]["battle_result"] = battleResult;

            CompleteTask(task, response);
            Plugin.Logger.LogInfo(
                $"[OnlineTaskRouter] 本地房间结束响应：task={task.GetType().Name}, " +
                $"socket_result={socketResult}, battle_result={battleResult}, " +
                $"is_retire={ReadInt(task.Params, "is_retire", 0)}");
            yield break;
        }

        private static IEnumerator ProcessRoomBattleInitialize(NetworkTask task)
        {
            RoomInfoMessage room = OnlineRuntime.CurrentRoomInfo;
            if (!OnlineRuntime.IsEnabled || room == null)
            {
                FailTask(task, "ROOM_INITIALIZE_FAILED", "The current Socket.IO room is unavailable");
                yield break;
            }

            string battleId = room.BattleId ?? room.RoomId;
            JsonData response = CreateSuccessEnvelope();
            JsonData body = response["data"];
            body["battle_id"] = battleId ?? string.Empty;
            // The native history parser reads Count, so use objects, not null JsonData.
            JsonData ownHistory = new JsonData();
            ownHistory.SetJsonType(JsonType.Object);
            JsonData opponentHistory = new JsonData();
            opponentHistory.SetJsonType(JsonType.Object);
            body["my_battle_result"] = ownHistory;
            body["opponent_battle_result"] = opponentHistory;
            body["used_deck"] = 0;
            body["is_settled"] = 0;

            CompleteTask(task, response);
            Plugin.Logger.LogInfo(
                $"[OnlineTaskRouter] 本地房间对战初始化响应：battle_id={battleId}");
            yield break;
        }

        private static int GetRoomBattleResult(NetworkBattleReceiver.RESULT_CODE result)
        {
            // HTTP settlement uses 0=lose, 1=win, 2=no contest, not Socket codes.
            switch (result)
            {
                case NetworkBattleReceiver.RESULT_CODE.LifeWin:
                case NetworkBattleReceiver.RESULT_CODE.DeckoutWin:
                case NetworkBattleReceiver.RESULT_CODE.RetireWin:
                case NetworkBattleReceiver.RESULT_CODE.SpecialWin:
                case NetworkBattleReceiver.RESULT_CODE.DisconnectWin:
                case NetworkBattleReceiver.RESULT_CODE.FirstcardWin:
                case NetworkBattleReceiver.RESULT_CODE.TurnendWin:
                case NetworkBattleReceiver.RESULT_CODE.TurnstartWin:
                    return 1;
                case NetworkBattleReceiver.RESULT_CODE.LifeLose:
                case NetworkBattleReceiver.RESULT_CODE.DeckoutLose:
                case NetworkBattleReceiver.RESULT_CODE.RetireLose:
                case NetworkBattleReceiver.RESULT_CODE.SpecialLose:
                case NetworkBattleReceiver.RESULT_CODE.DisconnectLose:
                case NetworkBattleReceiver.RESULT_CODE.FirstcardLose:
                case NetworkBattleReceiver.RESULT_CODE.TurnendLose:
                case NetworkBattleReceiver.RESULT_CODE.TurnstartLose:
                case NetworkBattleReceiver.RESULT_CODE.MaxTurnLose:
                    return 0;
                case NetworkBattleReceiver.RESULT_CODE.NoContest:
                case NetworkBattleReceiver.RESULT_CODE.Invalid:
                case NetworkBattleReceiver.RESULT_CODE.Error:
                    return 2;
                default:
                    Plugin.Logger.LogWarning(
                        $"[OnlineTaskRouter] 房间结束没有终局 Socket 判定 ({result})；" +
                        "返回无胜负");
                    return 2;
            }
        }

        private static IEnumerator ProcessEnterRoom(NetworkTask task)
        {
            string roomCode = ReadString(task.Params, "room_id");
            if (string.IsNullOrWhiteSpace(roomCode))
            {
                FailTask(task, "INVALID_ROOM_ID", "Room code is empty");
                yield break;
            }

            Plugin.Logger.LogInfo($"[OnlineTaskRouter] 正在加入房间：{roomCode}");
            // 动态刷新社区节点（最多等 2.5 秒，失败自动落缓存/内置池）。
            yield return OnlineRuntime.FetchCommunityPeersRoutine();
            if (!OnlineRuntime.BeginGuestJoin(roomCode, out string beginError))
            {
                FailTask(task, "ROOM_JOIN_FAILED", beginError ?? OnlineRuntime.LastError ?? "Unable to join room");
                yield break;
            }

            // 等提权脚本完成"发现网→领取密钥→战斗网"全流程（不阻塞主线程，
            // 游戏加载动画照常转）。超时或失败给出可读的错误；提权脚本自己放弃
            // （会话日志出现 FAILED/FATAL）时立刻中止，不等满超时。
            long joinDeadline = DateTime.UtcNow.AddMilliseconds(180000).Ticks;
            while (!OnlineRuntime.IsGuestTunnelReady())
            {
                string sessionFailure = TunnelManager.PollSessionFailure();
                if (sessionFailure != null)
                {
                    TunnelManager.DumpDiagnostics("客机加入失败（提权脚本报告：" + sessionFailure + "）");
                    OnlineRuntime.CancelGuestJoin();
                    FailTask(task, "ROOM_JOIN_FAILED",
                        "加入失败：" + sessionFailure + "。详见日志。");
                    yield break;
                }

                if (DateTime.UtcNow.Ticks > joinDeadline)
                {
                    TunnelManager.DumpDiagnostics("客机加入超时（协程路径，等虚拟网 180s）");
                    OnlineRuntime.CancelGuestJoin();
                    FailTask(task, "ROOM_JOIN_TIMEOUT",
                        "加入超时（3 分钟）：房号可能不存在、房主未就绪，或网络受限。详见日志。");
                    yield break;
                }
                yield return null;
            }

            // 规则领取在后台线程重试（最长 ~95s：10 次×[8s 超时+1.5s 间隔]，
            // 协程在这里每帧轮询——绝不在主线程 Sleep（2026-10-08 审计教训：
            // CompleteGuestJoin 在主线程协程里跑，同步重试会冻住游戏）。
            OnlineRuntime.BeginGuestRulesFetch();
            long rulesDeadline = DateTime.UtcNow.AddMilliseconds(150000).Ticks;
            while (OnlineRuntime.GuestRulesFetchPending)
            {
                if (DateTime.UtcNow.Ticks > rulesDeadline)
                {
                    TunnelManager.DumpDiagnostics("客机领取规则超时（150s，战斗网未通向房主）");
                    OnlineRuntime.CancelGuestJoin();
                    FailTask(task, "ROOM_JOIN_TIMEOUT",
                        "领取房主赛制规则超时：战斗网始终未通向房主。详见日志。");
                    yield break;
                }
                yield return null;
            }

            if (!OnlineRuntime.CompleteGuestJoin())
            {
                OnlineRuntime.CancelGuestJoin();
                FailTask(task, "ROOM_JOIN_FAILED",
                    OnlineRuntime.LastError ?? "虚拟网已就绪但房间状态装配失败");
                yield break;
            }

            JoinSuccessResponse joined = OnlineRuntime.LastJoinSuccess;
            RoomInfoMessage room = OnlineRuntime.CurrentRoomInfo;
            RoomRules rules = joined?.Rules ?? room?.Rules ?? new RoomRules();
            Plugin.Logger.LogInfo(
                $"[OnlineTaskRouter] 客机房间赛制：{rules.CustomFormatId} " +
                $"({rules.CustomFormat?.DisplayName ?? "<unknown>"})");
            PlayerInfo opponent = FindHost(joined, room);

            JsonData data = CreateSuccessEnvelope();
            JsonData body = data["data"];
            body["room_id"] = joined?.RoomId ?? room?.RoomId ?? roomCode;
            body["display_room_id"] = joined?.RoomId ?? room?.RoomId ?? roomCode;
            body["battle_id"] = joined?.BattleId ?? room?.BattleId ?? joined?.RoomId ?? roomCode;
            body["result_reason"] = 0;
            body["is_friend"] = 0;
            body["guild_id"] = 0;
            body["oppo_guild_id"] = 0;
            body["battle_type"] = rules.BattleType;
            body["deck_format"] = rules.DeckFormat;
            body["battle_rule"] = rules.BattleRule;
            body["two_pick_type"] = rules.TwoPickType;
            body["is_deck_confirmable"] = rules.IsDeckConfirmable ? 1 : 0;
            body["node_server_url"] = BuildNodeServerUrl();
            Plugin.Logger.LogInfo($"[OnlineTaskRouter] 客机 node_server_url：{BuildNodeServerUrl()}");
            body["is_invitation_user"] = false;
            body["is_enabled_all_card"] = false;

            JsonData opponentData = new JsonData();
            opponentData["oppoId"] = opponent?.ViewerId ?? 1;
            opponentData["battlePoint"] = opponent?.BattlePoint ?? 0;
            opponentData["degreeId"] = opponent?.DegreeId ?? 0;
            opponentData["emblemId"] = opponent?.EmblemId ?? 0L;
            opponentData["country_code"] = opponent?.CountryCode ?? "";
            opponentData["rank"] = opponent?.Rank ?? 0;
            opponentData["max_rank"] = opponent?.Rank ?? 0;
            opponentData["userName"] = opponent?.Name ?? "Host";
            opponentData["isOfficial"] = opponent?.IsOfficial == true ? 1 : 0;
            body["oppo_info"] = opponentData;

            CompleteTask(task, data);
            Plugin.Logger.LogInfo($"[OnlineTaskRouter] 已成功加入房间：{joined?.RoomId}；任务回调完成");
            yield break;
        }

        private static IEnumerator ProcessCloseRoom(NetworkTask task)
        {
            Plugin.Logger.LogInfo("[OnlineTaskRouter] 正在关闭房主房间");

            if (!OnlineRuntime.IsServerRunning)
            {
                FailTask(task, "ROOM_CLOSE_FAILED", "Host room server is not running");
                yield break;
            }

            JsonData data = CreateSuccessEnvelope();
            data["data"]["room_result"] = 1;
            data["data"]["room_id"] = OnlineRuntime.CurrentRoomInfo?.RoomId ?? string.Empty;
            CompleteTask(task, data);
            OnlineRuntime.StopServer();
            Plugin.Logger.LogInfo("[OnlineTaskRouter] 房主房间已关闭，Socket.IO 服务器已停止");
            yield break;
        }

        private static IEnumerator ProcessLeaveRoom(NetworkTask task)
        {
            string roomId = ReadString(task.Params, "room_id") ?? string.Empty;
            Plugin.Logger.LogInfo($"[OnlineTaskRouter] 正在离开房间 {roomId}");

            JsonData data = CreateSuccessEnvelope();
            data["data"]["room_id"] = roomId;
            data["data"]["result_reason"] = 0;
            data["data"]["room_result"] = 1;
            CompleteTask(task, data);
            OnlineRuntime.Disconnect();
            Plugin.Logger.LogInfo("[OnlineTaskRouter] 客机离开房间完成");
            yield break;
        }

        private static IEnumerator ProcessSetDeck(NetworkTask task)
        {
            int deckNo = ReadInt(task.Params, "deck_no", 0);
            if (!ValidateLocalDeck(deckNo, out DeckData deck, out string reason))
            {
                FailTask(task, "DECK_FORMAT_INVALID", reason ?? "Deck does not satisfy the room format");
                yield break;
            }

            // mod 卡数据一致性核对：卡组（含衍生 token）涉及的 Mods/CardMaster
            // 文件必须双方都有且内容一致，否则拒绝选卡并弹窗。
            // 原生/试用卡组 deck 为 null（ValidateLocalDeck 交给客户端校验），
            // 没有 mod 卡，无需核对——这里曾因未判空直接 NRE（2026-10-08 审计）。
            if (deck != null && !ReportDeckModFingerprints(deck.GetCardIdList(), out string fingerprintReason))
            {
                FailTask(task, "MOD_CARD_MISMATCH", fingerprintReason ?? "mod 卡数据核对失败");
                yield break;
            }

            CompleteTask(task, CreateSuccessEnvelope());
            yield break;
        }

        private static IEnumerator ProcessChooseDeck(NetworkTask task)
        {
            object raw = ReadMember(task.Params, "deck_no_list");
            List<int> deckNos = ReadIntList(raw);
            if (deckNos.Count == 0)
            {
                FailTask(task, "DECK_FORMAT_INVALID", "No deck was submitted");
                yield break;
            }

            var decks = new List<DeckData>(deckNos.Count);
            var chooseCardIds = new List<int>();
            foreach (int deckNo in deckNos)
            {
                if (!ValidateLocalDeck(deckNo, out DeckData deck, out string reason))
                {
                    FailTask(task, "DECK_FORMAT_INVALID", reason ?? "Deck does not satisfy the room format");
                    yield break;
                }
                decks.Add(deck);
                if (deck != null)
                    chooseCardIds.AddRange(deck.GetCardIdList());
            }

            // 多副卡组（BO3/BO5）合并成一张指纹表：任一副卡组用到的 mod 卡都在核对范围。
            if (!ReportDeckModFingerprints(chooseCardIds, out string fingerprintReason))
            {
                FailTask(task, "MOD_CARD_MISMATCH", fingerprintReason ?? "mod 卡数据核对失败");
                yield break;
            }

            CompleteTask(task, CreateSuccessEnvelope());
            yield break;
        }

        /// <summary>
        /// 把卡组（含衍生 token）涉及的 mod 文件指纹表报到房主并参与比对。
        /// 房主本地直接登记；客机经战斗网 /sbfp 上报——房主侧比对结果写回
        /// HTTP 响应，不一致时客机当场弹窗拒绝。
        /// </summary>
        private static bool ReportDeckModFingerprints(
            IEnumerable<int> cardIds, out string reason)
        {
            reason = null;
            Dictionary<string, string> table = ModCardSync.BuildDeckFingerprintTable(
                cardIds, out string buildError);
            if (buildError != null)
            {
                reason = "无法核对 mod 卡数据（本地扫描失败: " + buildError + "），已取消选卡";
                return false;
            }

            Plugin.Logger.LogInfo(
                $"[OnlineTaskRouter] mod 卡指纹表 {table.Count} 张涉及卡的定义（卡组卡 {(cardIds?.Count() ?? 0)} 张）");
            return OnlineRuntime.IsServerRunning
                ? OnlineRuntime.ReportHostDeckFingerprints(table, out reason)
                : OnlineRuntime.ReportDeckFingerprintsToHost(table, out reason);
        }

        private static bool ValidateLocalDeck(int deckNo, out DeckData deckData, out string reason)
        {
            reason = null;
            deckData = null;
            if (deckNo <= 0)
            {
                reason = "Deck ID is invalid";
                return false;
            }

            try
            {
                JsonData source = Data.Load?.data?.UserDeckListUnlimited;
                if (source == null)
                {
                    reason = "Local deck data is unavailable";
                    return false;
                }

                DeckData deck = DeckListUtility.CreateDeckGroup(
                        source,
                        Format.Unlimited,
                        DeckAttributeType.CustomDeck)
                    .DeckDataList
                    .Find(item => item.GetDeckID() == deckNo);
                if (deck == null || deck.IsNoCard())
                {
                    // Trial/default decks are supplied by the game's native
                    // deck groups rather than UserDeckListUnlimited. Their
                    // DeckData is still checked by the selection UI, so the
                    // local task adapter must not reject them as unknown.
                    Plugin.Logger.LogDebug(
                        $"[OnlineTaskRouter] 卡组 {deckNo} 不在本地自定义卡组列表中；" +
                        "将原生卡组校验交给客户端。");
                    return true;
                }
                deckData = deck;

                CustomFormatDefinition definition = CustomFormatContext.RoomFormat;
                // 卡组绑定的赛制必须与房间赛制同名（都按本地文件解析）；
                // 名字不同直接拒绝，避免“摩登房里塞无限卡组”这类错配。
                string deckFormatId = CustomDeckStore.GetDeckFormatId(deckNo);
                if (!string.Equals(deckFormatId, definition.Id, StringComparison.OrdinalIgnoreCase))
                {
                    string deckFormatName = CustomFormats.TryGet(deckFormatId, out CustomFormatDefinition deckFormat)
                        ? deckFormat.DisplayName
                        : deckFormatId;
                    reason = $"该卡组属于赛制「{deckFormatName}」，与房间赛制「{definition.DisplayName}」不一致";
                    Plugin.Logger.LogWarning(
                        $"[OnlineTaskRouter] 已拒绝卡组 {deckNo}：赛制不匹配 " +
                        $"(deck={deckFormatId}, room={definition.Id})");
                    return false;
                }
                if (!CustomFormats.IsDeckCompliant(
                    deck.GetCardIdList(),
                    definition,
                    deck.GetDeckClassID(),
                    CardMaster.GetInstanceForBattle(),
                    out CustomFormatViolation violation))
                {
                    reason = $"{definition.DisplayName}: {CustomFormatViolationText.Describe(
                        violation,
                        CardMaster.GetInstanceForBattle())}";
                    Plugin.Logger.LogWarning(
                        $"[OnlineTaskRouter] 已拒绝卡组 {deckNo}（{definition.Id}）：{reason}");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                Plugin.Logger.LogError($"[OnlineTaskRouter] 卡组校验失败：{ex}");
                return false;
            }
        }

        private static bool IsRoomBattleDoMatchingTask(string taskTypeName)
        {
            return !string.IsNullOrEmpty(taskTypeName) &&
                   taskTypeName.StartsWith("RoomBattle", StringComparison.Ordinal) &&
                   taskTypeName.EndsWith("DoMatchingTask", StringComparison.Ordinal);
        }

        private static int GetCurrentCardMasterId()
        {
            try
            {
                int value = (int)CardMaster.BatttleCardMasterId;
                return value > 0 ? value : 1;
            }
            catch
            {
                return 1;
            }
        }

        private static List<int> ReadIntList(object value)
        {
            var result = new List<int>();
            if (value == null)
                return result;
            if (value is int[] intArray)
            {
                result.AddRange(intArray);
                return result;
            }
            if (value is IEnumerable enumerable)
            {
                foreach (object item in enumerable)
                {
                    try
                    {
                        result.Add(Convert.ToInt32(item));
                    }
                    catch
                    {
                    }
                }
            }
            return result;
        }

        private static IEnumerator EmptyCoroutine()
        {
            yield break;
        }

        private static RoomRules ReadRoomRules(object parameters)
        {
            int battleRule = ReadInt(parameters, "battle_rule", 1);
            CustomFormatDefinition format = CustomFormats.Get(
                CustomRoomFormatSelection.SelectedFormatId).Clone();
            return new RoomRules
            {
                BattleType = ReadInt(parameters, "battle_type", 3),
                BattleRule = battleRule,
                DeckFormat = Data.FormatConvertApi(Format.Unlimited),
                TwoPickType = ReadInt(parameters, "two_pick_type", 0),
                BestOf = battleRule == 3 || battleRule == 5 ? 5 :
                    battleRule == 2 || battleRule == 4 ? 3 : 1,
                AllowSpectators = ReadInt(parameters, "can_friend_watch", 0) != 0 ||
                                  ReadInt(parameters, "can_guild_watch", 0) != 0,
                CustomFormat = format,
                DeckRules = new DeckRules
                {
                    FormatId = format.Id,
                    DeckSize = format.DeckSizeLimit ?? int.MaxValue,
                    CardLimit = format.SameCardLimit ?? int.MaxValue
                }
            };
        }

        private static PlayerInfo FindHost(JoinSuccessResponse joined, RoomInfoMessage room)
        {
            var players = joined?.Players ?? room?.Players;
            if (players == null)
                return null;
            foreach (PlayerInfo player in players)
            {
                if (player.IsHost)
                    return player;
            }
            return null;
        }

        private static int ReadInt(object target, string name, int fallback)
        {
            object value = ReadMember(target, name);
            if (value == null)
                return fallback;
            try
            {
                return Convert.ToInt32(value);
            }
            catch
            {
                return fallback;
            }
        }

        private static string ReadString(object target, string name)
        {
            return ReadMember(target, name) as string;
        }

        private static object ReadMember(object target, string name)
        {
            if (target == null)
                return null;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type type = target.GetType();
            FieldInfo field = type.GetField(name, flags);
            if (field != null)
                return field.GetValue(target);
            PropertyInfo property = type.GetProperty(name, flags);
            return property?.GetValue(target, null);
        }

        private static JsonData CreateSuccessEnvelope()
        {
            JsonData response = new JsonData();
            response["data"] = new JsonData();
            response["data_headers"] = new JsonData();
            response["data_headers"]["result_code"] = 1;
            response["data_headers"]["servertime"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return response;
        }

        private static string BuildNodeServerUrl()
        {
            return OnlineRuntime.SocketIoUrl ?? string.Empty;
        }

        private static void CompleteTask(NetworkTask task, JsonData response)
        {
            task.SetResponseData(response);
            task.CheckResultCodeToPopupCreate_ReturnStatus(0);
        }

        private static void FailTask(NetworkTask task, string errorCode, string message)
        {
            // 房间任务失败此前在日志里完全隐形（只改响应、不落盘），
            // 2026-10-09 的「卡死」排查因此绕了很久。任何失败都必须留一行。
            Plugin.Logger.LogWarning(
                $"[OnlineTaskRouter] 房间任务 {task?.GetType().Name ?? "<null>"} 失败：" +
                $"{errorCode} {message}");
            JsonData response = new JsonData();
            response["data"] = new JsonData();
            response["data_headers"] = new JsonData();
            response["data_headers"]["result_code"] = 0;
            response["data_headers"]["servertime"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            response["error"] = new JsonData();
            response["error"]["code"] = errorCode;
            response["error"]["message"] = message ?? "Room task failed";
            task.SetResponseData(response);
            task.CallbackOnFailure?.Invoke(NetworkTask.ResultCode.Error);
        }
    }
}
