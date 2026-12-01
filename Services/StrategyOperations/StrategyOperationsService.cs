using System.Collections.Concurrent;
using DumbTrader.StrategyWorker;

namespace DumbTrader.Services;

internal sealed class StrategyOperationsService(ResearchStore store, StrategyLabService lab, TimeProvider clock)
{
    internal StrategyRun Start(Guid validationId, string account, string mode, string? instrumentId = null,
        Guid? owner = null, string? requestKey = null, OperationAuthorization? authorization = null)
    {
        account = NormalizeAccount(account);
        if (account.Length == 23 && (account.StartsWith("PA-", StringComparison.Ordinal) || account.StartsWith("PB-", StringComparison.Ordinal))
            && account[3..].All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("이 형식의 별칭은 독립 실험 계정에 예약되어 있습니다.");
        var hash = RoslynScriptRunner.ComputeHash(ResearchJson.Write(new { validationId, account, mode, instrumentId }));
        if (owner is { } client && requestKey is { } key && store.RunRequest(client, key, hash) is { } existing) return existing;
        var definition = Definition(validationId, account, mode) with { Owner = owner, InitialAuthorization = authorization };
        if (instrumentId is not null && instrumentId != definition.Target.InstrumentId)
            throw new MarketReadException("TARGET_CHANGED", "검증 결과의 종목 ID와 요청 종목이 일치해야 합니다.");
        return store.CreateRun(definition, requestKey, hash);
    }

    internal PaperPair StartPair(Guid validationId, DateTimeOffset through, Guid requestId)
    {
        if (store.Pair(requestId) is { } existing)
        {
            if (existing.A.ValidationId != validationId || existing.A.Pair!.ThroughUtc != through)
                throw new InvalidOperationException("같은 실험 ID에 다른 조건이 등록되어 있습니다.");
            return existing;
        }
        var now = clock.GetUtcNow();
        if (through <= now) throw new ArgumentException("실험 종료일은 현재보다 늦어야 합니다.");
        var suffix = requestId.ToString("N")[..20].ToUpperInvariant();
        var a = Definition(validationId, "PA-" + suffix, "paper");
        var b = Definition(validationId, "PB-" + suffix, "paper");
        var membership = new PairMembership(requestId, "A", a.Id, through, lab.RequireDraft(a.DraftId).DecisionId);
        var validation = store.ValidationById(validationId)!;
        return store.CreatePair(new(requestId, a with { StartedAtUtc = now, Pair = membership },
            b with { StartedAtUtc = now, Pair = membership with { Arm = "B" } }, validation.DatasetHash, now, "waiting")
            { ValidationPolicy = validation.PolicyVersion });
    }

    internal StrategyRun Stop(Guid id)
    {
        if (Require(id).Definition.Pair is not { } pair) return Transition(id, null);
        store.StopPair(pair.ExperimentId, clock.GetUtcNow());
        return Require(id);
    }

    internal StrategyRun ScheduleReplacement(Guid runId, Guid validationId, OperationAuthorization? authorization = null)
    {
        var run = Require(runId);
        if (run.Definition.Pair is not null) throw new InvalidOperationException("실험 중 판본은 고정됩니다.");
        if (run.Definition.Mode != "paper")
            throw new InvalidOperationException("모의 운용 판본만 교체할 수 있습니다.");
        var replacement = Definition(validationId, run.Definition.Account, "paper") with
        {
            Owner = run.Definition.Owner, InitialAuthorization = authorization ?? run.Checkpoint.Authorization
        };
        if (replacement.Target.InstrumentId != run.Definition.Target.InstrumentId ||
            replacement.Target.Interval != run.Definition.Target.Interval)
            throw new InvalidOperationException("같은 계약과 봉 주기에 대해 검증된 판본을 선택하세요.");
        if (replacement.ValidationId == run.Definition.ValidationId)
            throw new InvalidOperationException("이미 운용 중인 판본입니다.");
        return Transition(runId, replacement);
    }

    internal void RenewAuthorization(StrategyRun run, OperationAuthorization authorization)
    {
        if (run.Definition.InitialAuthorization is null || run.Checkpoint.State == "stopped" ||
            run.Checkpoint.Authorization == authorization) return;
        var now = clock.GetUtcNow();
        store.CommitRun(run, run.Checkpoint with { Authorization = authorization },
            [new(Guid.NewGuid(), $"authorization/{authorization.DecisionId:N}", "control", now,
                null, null, "judgment_renewed", Detail: authorization.ExpiresAtUtc.ToString("O"))]);
    }

    private StrategyRun Transition(Guid id, StrategyRunDefinition? replacement)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var run = Require(id);
            var before = run.Checkpoint;
            if (before.State == "stopped") return run;
            if (before.State == "stopping" && before.Next?.ValidationId == replacement?.ValidationId) return run;
            var now = clock.GetUtcNow();
            var order = before.Order?.ExitOnly == true ? before.Order : null;
            var active = (before.Position?.Quantity ?? 0) != 0;
            var next = before with
            {
                State = active ? "stopping" : "stopped", Order = order, Next = active ? replacement : null,
                Detail = active ? "신규 진입 중단 · 이전 판본이 청산 담당" : replacement is null ? "운용 종료" : "포지션 없이 교체 완료",
                UpdatedAtUtc = before.UpdatedAtUtc
            };
            var events = new List<OperationAudit>
            {
                new(Guid.NewGuid(), $"transition/{run.Revision}", "control", now, null, null, next.State, Detail: next.Detail)
            };
            if (before.Order is { ExitOnly: false } previous)
                events.Add(new(Guid.NewGuid(), $"cancel/{previous.Id:N}", "order", now, previous.BarClosedAtUtc,
                    previous.Action, "entry_cancelled", previous.Remaining, OrderId: previous.Id));
            if (store.CommitRun(run, next, events, active ? null : replacement is null ? null : replacement with { StartedAtUtc = now }))
                return Require(id);
        }
        throw new InvalidOperationException("운용 상태가 갱신 중입니다. 다시 조회하세요.");
    }

    internal StrategyRun Require(Guid id) => store.Run(id) ?? throw new MarketReadException("NOT_FOUND", "해당 운용 기록이 없습니다.");

    private static string NormalizeAccount(string account)
    {
        account = account.Trim().ToUpperInvariant();
        if (account.Length is < 1 or > 24 || !account.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
            throw MarketReadArguments.Invalid("모의 계정 별칭은 영문자, 숫자, 하이픈 및 밑줄 1~24자입니다.");
        return account;
    }

    private StrategyRunDefinition Definition(Guid validationId, string account, string mode)
    {
        if (mode is not ("shadow" or "paper"))
            throw MarketReadArguments.Invalid("그림자 또는 모의 운용을 선택하세요.");
        var validation = store.ValidationById(validationId);
        if (validation is not { Passed: true })
            throw new MarketReadException("VALIDATION_REQUIRED", "최종 검증을 통과한 판본만 운용할 수 있습니다.");
        var draft = lab.RequireDraft(validation.DraftId);
        var dataset = store.Dataset(validation.DatasetId);
        var review = store.DraftReview(draft.Id);
        if (dataset is null || dataset.Hash != validation.DatasetHash ||
            ResearchDatasetCapture.Hash(draft, dataset.Bars, dataset.Policy, dataset.ChampionCode, dataset.ChampionId) != dataset.Hash)
            throw new MarketReadException("DATASET_CHANGED", "검증 자료와 해시가 일치하지 않습니다.");
        if (review is not { Passed: true } || review.SourceHash != draft.SourceHash || validation.SourceHash != draft.SourceHash ||
            !lab.SourceMatches(draft))
            throw new MarketReadException("SOURCE_CHANGED", "검토와 검증을 거친 같은 전략 소스가 필요합니다.");
        if (mode == "paper" && !store.Shadows(draft.InstrumentId, validationId)
                .Any(run => new StrategyRunReport(run, 0, []).ShadowQualified))
            throw new MarketReadException("SHADOW_REQUIRED", "같은 검증 판본의 그림자 운용 표본과 일치 조건을 먼저 확보하세요.");
        return new(Guid.NewGuid(), draft.Id, validation.Id, account, mode,
            new(draft.InstrumentId, draft.Instrument, draft.Interval), draft.SourceHash, draft.Spec.WarmupBars,
            dataset.Policy, clock.GetUtcNow(), dataset.ChampionCode, dataset.ChampionId);
    }
}

internal sealed class StrategyOperationEngine(ResearchStore store, IStrategyWorkerFactory workers,
    StrategyCandidateRepository strategies, StrategyCompiler compiler, TimeProvider clock, MarketReadState? feed = null,
    ResearchOptionsStore? researchSettings = null) : IDisposable
{
    private readonly ConcurrentDictionary<Guid, IStrategyWorkerSession> _sessions = new();

    internal async Task EvaluateAsync(StrategyRun run, IReadOnlyList<OperationCandle> candles, CancellationToken token)
    {
        var state = run.Checkpoint;
        var definition = run.Definition;
        var now = clock.GetUtcNow();
        if (state.State is not ("running" or "stopping")) return;
        var eligible = candles.Where(item => item.ReceivedAtUtc <= now &&
            item.Bar.ClosesAtUtc > definition.StartedAtUtc && item.Bar.ClosesAtUtc <= now).ToArray();
        if (eligible.Length == 0) return;
        var latest = eligible[^1].Bar;
        if (state.LastBar is { } last && latest.OpensAtUtc <= last.OpensAtUtc)
        {
            if (last.OpensAtUtc == latest.OpensAtUtc && latest != last)
                RecordCorrection(run, latest, now);
            return;
        }
        var missed = eligible.Count(row => state.LastBar is null || row.Bar.OpensAtUtc > state.LastBar.OpensAtUtc) - 1;
        var historicalGap = IsIntradayGap(definition, state.LastBar, latest);
        var expired = now >= PaperExecution.Deadline(definition.Target, latest.ClosesAtUtc);
        if (definition.Target.Interval == "1d" && now - latest.ClosesAtUtc > TimeSpan.FromHours(5)) expired = true;
        var history = candles.Where(candle => candle.ReceivedAtUtc is null || candle.ReceivedAtUtc <= now)
            .Select(candle => candle.Bar).Where(bar => bar.ClosesAtUtc <= latest.OpensAtUtc)
            .TakeLast(WorkerProtocol.MaximumHistory).ToArray();
        var audit = new List<OperationAudit>();
        var next = state with
        {
            LastBar = latest, UpdatedAtUtc = now, Gaps = state.Gaps + Math.Max(0, missed) + (historicalGap ? 1 : 0) + (expired ? 1 : 0)
        };
        if (state.Order is { } pending && pending.DeadlineUtc <= now)
        {
            audit.Add(Audit($"expire/{pending.Id:N}", "order", now, latest, pending.Action,
                "expired", pending.Remaining, orderId: pending.Id));
            next = next with { Order = null };
        }
        if (expired || history.Length < definition.WarmupBars)
        {
            var detail = expired ? "이미 실행 기회가 지난 완성봉" : "전략 준비 봉 부족";
            audit.Add(Audit(BarKey(latest), "bar", now, latest, null, expired ? "stale" : "warmup", detail: detail));
            store.CommitRun(run, next with { Detail = detail }, audit);
            return;
        }

        var position = PaperExecution.Mark(definition.Target.Instrument, definition.Policy, state.Position ?? new(), latest.Close, now, latest.ClosesAtUtc);
        var input = new WorkerInput(latest, history, position.Quantity);
        var pair = definition.Pair;
        var originKey = $"origin/{latest.OpensAtUtc.UtcTicks}";
        OperationAudit? origin = null;
        if (pair?.Arm == "B")
        {
            origin = store.PairObservation(pair.ControlRunId, originKey);
            // The observation and A's checkpoint are committed together. Retry a lagging control next poll.
            if (origin is null && position.Quantity == 0 && state.State == "running" &&
                store.PairObservation(pair.ControlRunId, BarKey(latest)) is null) return;
        }
        ScriptResult signal;
        ScriptResult second;
        try
        {
            if (pair?.Arm == "B" && position.Quantity == 0)
            {
                signal = new(true, origin?.Action ?? "HOLD", (int)(origin?.Quantity ?? 0));
                second = signal;
            }
            else
            {
                var session = await SessionAsync(definition, token).ConfigureAwait(false);
                signal = await session.StepAsync(input, token).ConfigureAwait(false);
                second = definition.Mode == "shadow" ? await session.StepAsync(input, token).ConfigureAwait(false) : signal;
                if (pair?.Arm == "A" && state.State == "running" && now < pair.ThroughUtc)
                {
                    // Evaluate the common entry opportunity independently of either account's holdings.
                    var entry = position.Quantity == 0 ? signal : await session.StepAsync(new(latest, history, 0), token).ConfigureAwait(false);
                    if (entry.Success && entry.Count > 0 && (entry.Message == "BUY" || entry.Message == "SELL" && definition.Target.Instrument.Market != "Stock"))
                        origin = Audit(originKey, "opportunity", clock.GetUtcNow(), latest, entry.Message, "confirmed", entry.Count);
                }
            }
        }
        catch
        {
            RemoveSession(definition.Id);
            throw;
        }
        now = clock.GetUtcNow();
        if (now >= PaperExecution.Deadline(definition.Target, latest.ClosesAtUtc) ||
            (definition.Target.Interval == "1d" && now - latest.ClosesAtUtc > TimeSpan.FromHours(5)))
        {
            audit.Add(Audit(BarKey(latest), "bar", now, latest, null, "stale_after_execution"));
            store.CommitRun(run, next with { UpdatedAtUtc = now, Gaps = next.Gaps + 1, Detail = "실행 중 완성봉 기한 만료" }, audit);
            return;
        }

        var action = signal.Message is "BUY" or "SELL";
        if (pair?.Arm == "A" && now >= pair.ThroughUtc) origin = null;
        if (origin is not null && pair?.Arm == "A")
        {
            origin = origin with { AtUtc = now, OriginId = origin.Id, Price = latest.Close };
            audit.Add(origin);
        }
        // Shadow qualification compares order decisions. Optional chart observations are descriptive.
        var agrees = signal.Success == second.Success && signal.Message == second.Message && signal.Count == second.Count;
        var comparison = definition.ChampionCode is { } code && definition.Mode == "shadow"
            ? (await ResearchReplay.Champion(code, compiler)(input, token).ConfigureAwait(false)).Message : null;
        next = next with
        {
            Position = position, UpdatedAtUtc = now, Bars = state.Bars + 1, Signals = state.Signals + (action ? 1 : 0),
            Agreement = state.Agreement + (agrees ? 1 : 0), Differences = state.Differences + (agrees ? 0 : 1),
            Detail = action ? "신호 관측" : "현재 봉은 관망"
        };
        if (missed > 0 || historicalGap)
            audit.Add(Audit($"gap/{latest.OpensAtUtc.UtcTicks}", "gap", now, latest, null, "gap_detected", detail: $"누락 또는 거래 공백 {Math.Max(missed, 1)}"));
        audit.Add(Audit(BarKey(latest), "signal", now, latest, signal.Message, agrees ? "agreed" : "mismatch",
            signal.Count, detail: comparison is null ? null : $"기존 활성 후보 {comparison}")
            with { Candle = latest, Traces = signal.Traces, AvailableAtUtc = eligible[^1].ReceivedAtUtc });

        if (pair is not null && action && next.Order is { ExitOnly: false } remainder && position.Quantity != 0 &&
            Math.Sign(position.Quantity) != (signal.Message == "BUY" ? 1 : -1))
        {
            audit.Add(Audit($"protect/{remainder.Id:N}", "order", now, latest, remainder.Action, "protective_cancel",
                remainder.Remaining, orderId: remainder.Id) with { OriginId = remainder.OriginId });
            next = next with { Order = null };
        }
        if (definition.Mode == "paper" && action && next.Order is null && next.AwaitingDecision is null)
        {
            var direction = signal.Message == "BUY" ? 1 : -1;
            var exit = position.Quantity != 0 && Math.Sign(position.Quantity) != direction;
            var reference = origin?.Price ?? latest.Close;
            var enter = position.Quantity == 0 && CanEnter(definition, next, position, reference)
                && (pair is null || origin is not null && now < pair.ThroughUtc)
                && !(definition.Target.Instrument.Market == "Stock" && direction < 0);
            if (exit || enter)
            {
                var orderId = Guid.NewGuid();
                var size = exit ? Math.Abs(position.Quantity) : Math.Min(signal.Count, definition.Policy.MaxQuantity);
                var order = new PaperOrder(orderId, signal.Message, size, exit, !exit && origin is not null ? origin.AtUtc : now,
                    latest.ClosesAtUtc, PaperExecution.Deadline(definition.Target, latest.ClosesAtUtc), exit ? latest.Close : reference, state.Authorization)
                    { OriginId = exit ? null : origin?.Id };
                if (!exit && pair?.Arm == "B")
                    next = GateOrder(definition, next with { AwaitingDecision = order }, order, now, audit);
                else
                {
                    next = next with { Order = order, Detail = "다음 거래 체결 대기" };
                    audit.Add(Audit($"submit/{orderId:N}", "order", now, latest, signal.Message, "queued", size, orderId: orderId)
                        with { DecisionId = order.Authorization?.DecisionId, OriginId = order.OriginId, Price = order.ReferencePrice });
                }
            }
            else
            {
                next = next with { Detail = "포지션·한도 또는 신규 진입 중지로 차단" };
                audit.Add(Audit($"blocked/{latest.OpensAtUtc.UtcTicks}", "order", now, latest, signal.Message, "blocked", signal.Count));
            }
        }
        token.ThrowIfCancellationRequested();
        if (origin is not null)
        {
            var participated = audit.Any(item => item.Kind == "order" && item.OriginId == origin.Id);
            if (!participated)
                audit.Add(Audit($"unavailable/{origin.Id:N}", "order", now, latest, origin.Action, "unavailable", origin.Quantity)
                    with { OriginId = origin.Id });
        }
        if (store.CommitRun(run, next, audit))
        {
            if (pair?.Arm == "A" && origin is not null)
                feed?.RecordSignal(definition.Target.Instrument.Market, definition.Target.Instrument.Symbol,
                    definition.Mode, origin.Action!, origin.Quantity, definition.SourceHash, origin.AtUtc, origin.Id);
            else if (pair is null && action)
                feed?.RecordSignal(definition.Target.Instrument.Market, definition.Target.Instrument.Symbol,
                    definition.Mode, signal.Message, signal.Count, definition.SourceHash, now);
        }
    }

    internal bool ProcessTrade(StrategyRun run, OperationTrade trade)
    {
        var definition = run.Definition;
        if (trade.Market != definition.Target.Instrument.Market || trade.Symbol != definition.Target.Instrument.Symbol) return true;
        if (run.Checkpoint.AwaitingDecision is not null)
        {
            if (!ResolveGate(run, clock.GetUtcNow(), out var changed)) return false;
            if (!changed) return true;
            run = store.Run(definition.Id)!;
        }
        var previous = run.Checkpoint;
        var order = previous.Order;
        if (definition.Mode != "paper" || previous.State is not ("running" or "stopping") ||
            order is null || trade.ReceivedAtUtc < order.SignalAtUtc || trade.TradeAtUtc < order.SignalAtUtc ||
            (previous.LastTradeUtc is { } last && trade.TradeAtUtc < last) ||
            !PaperExecution.MatchesExchangeClock(definition.Target, trade))
            return true;
        var now = clock.GetUtcNow();
        if (now >= order.DeadlineUtc || trade.TradeAtUtc >= order.DeadlineUtc)
        {
            return Expire(run, now);
        }
        if (trade.TradeAtUtc > now.AddSeconds(2) || trade.ReceivedAtUtc > now.AddSeconds(2) ||
            trade.TradeAtUtc > trade.ReceivedAtUtc.AddSeconds(2) ||
            now - trade.ReceivedAtUtc > TimeSpan.FromSeconds(8) || trade.ReceivedAtUtc - trade.TradeAtUtc > TimeSpan.FromSeconds(8) ||
            (definition.Target.Interval == "1d" && !PaperExecution.IsRegularStockTrade(trade, order.BarClosedAtUtc)))
            return true;
        var key = "fill/" + trade.EventKey;
        if (trade.Size <= 0 || !double.IsFinite(trade.Price) ||
            (definition.Target.Instrument.Market == "Stock" && trade.Price <= 0) ||
            store.HasOperationEvent(definition.Id, key)) return true;
        var current = PaperExecution.Mark(definition.Target.Instrument, definition.Policy, previous.Position ?? new(), trade.Price, now, trade.TradeAtUtc);
        if (!order.ExitOnly && (!CanEnter(definition, previous, current, trade.Price) ||
            order.Authorization?.ExpiresAtUtc <= now || definition.Pair?.ThroughUtc <= now))
        {
            var expiredVerdict = definition.Pair?.Arm == "B" && order.Authorization?.ExpiresAtUtc <= now;
            return store.CommitRun(run, previous with { Order = null, Detail = expiredVerdict ? "AI 허용 기한 만료" : "위험 한도에 따라 진입 잔량 취소", UpdatedAtUtc = now },
                [Audit($"risk/{order.Id:N}", "order", now, previous.LastBar, order.Action, expiredVerdict ? "ai_expired" : "risk_cancelled",
                    order.Remaining, orderId: order.Id) with { OriginId = order.OriginId, DecisionId = order.Authorization?.DecisionId }]);
        }
        var fill = PaperExecution.Fill(definition, current, order, trade);
        if (fill.Quantity == 0) return true;
        var position = PaperExecution.Mark(definition.Target.Instrument, definition.Policy, fill.Position, trade.Price, now, trade.TradeAtUtc);
        var remainder = order.Remaining - fill.Quantity;
        var completed = remainder == 0 || order.ExitOnly && position.Quantity == 0;
        var stopped = previous.State == "stopping" && position.Quantity == 0;
        var next = previous with
        {
            Position = position, Order = completed ? null : order with { Remaining = remainder },
            LastTradeUtc = trade.TradeAtUtc, UpdatedAtUtc = now, Detail = completed ? "모의 체결" : "모의 부분체결",
            State = stopped ? "stopped" : previous.State, Next = stopped ? null : previous.Next
        };
        var events = new List<OperationAudit>
        {
            new(Guid.NewGuid(), key, "fill", trade.TradeAtUtc, order.BarClosedAtUtc, order.Action,
                completed ? "filled" : "partial", fill.Quantity, trade.Price, fill.Cost, fill.Realized, position.Quantity, order.Id,
                ObservedAtUtc: now, DecisionId: order.Authorization?.DecisionId)
            {
                OriginId = order.OriginId, TradeVolume = trade.Size, ClosedLotNet = order.ExitOnly
                    ? fill.Realized - current.OpenCost * fill.Quantity / Math.Abs(current.Quantity) : null
            }
        };
        if (stopped)
            events.Add(Audit($"closed/{order.Id:N}", "control", now, previous.LastBar, null, "stopped"));
        var successor = stopped && previous.Next is { } replacement ? replacement with { StartedAtUtc = now } : null;
        return store.CommitRun(run, next, events, successor);
    }

    internal bool Expire(StrategyRun run, DateTimeOffset now)
    {
        if (run.Checkpoint.AwaitingDecision is not null) return ResolveGate(run, now, out _);
        if (run.Checkpoint.Order is not { } order || order.DeadlineUtc > now) return true;
        return store.CommitRun(run, run.Checkpoint with { Order = null, Detail = "유효 기간 경과 · 잔량 취소", UpdatedAtUtc = now },
            [Audit($"expire/{order.Id:N}", "order", now, run.Checkpoint.LastBar, order.Action, "expired", order.Remaining, orderId: order.Id)]);
    }

    private StrategyRunCheckpoint GateOrder(StrategyRunDefinition definition, StrategyRunCheckpoint state,
        PaperOrder order, DateTimeOffset now, List<OperationAudit> audit)
    {
        var decision = store.PairDecision(definition, order.SignalAtUtc, now);
        var timeout = now >= order.DeadlineUtc || now >= definition.Pair!.ThroughUtc || state.State != "running";
        var expired = decision is not null && decision.Expires <= now;
        string status;
        if (timeout) status = expired ? "ai_expired" : "ai_missing";
        else if (decision is null || expired)
        {
            status = expired ? "ai_wait_expired" : "ai_waiting";
            if (order.GateState == status) return state;
        }
        else if (decision.Incomplete || decision.Action is not ("select" or "maintain")) status = "ai_denied";
        else status = decision.Completed > order.SignalAtUtc ? "ai_delayed" : "ai_preapproved";
        audit.Add(new OperationAudit(Guid.NewGuid(), $"{status}/{order.Id:N}", "order", now, order.BarClosedAtUtc,
            order.Action, status, order.Remaining, Price: order.ReferencePrice, OrderId: order.Id, DecisionId: decision?.Id)
            { OriginId = order.OriginId, DecisionCompletedUtc = decision?.Completed });
        if (status is "ai_waiting" or "ai_wait_expired") return state with { AwaitingDecision = order with { GateState = status },
            Detail = expired ? "이전 AI 판단 만료 · 갱신 대기" : "AI 판단 대기" };
        if (status is "ai_preapproved" or "ai_delayed")
            return state with { AwaitingDecision = null, Order = order with
                { SignalAtUtc = decision!.Completed > order.SignalAtUtc ? decision.Completed : order.SignalAtUtc,
                    Authorization = new(decision.Id, decision.Expires) }, Detail = "AI 허용 · 다음 거래 대기" };
        return state with { AwaitingDecision = null, Detail = status switch { "ai_expired" => "AI 판단 만료", "ai_denied" => "AI 진입 거절", _ => "유효 시간 내 AI 응답 없음" } };
    }

    private bool ResolveGate(StrategyRun run, DateTimeOffset now, out bool changed)
    {
        changed = false;
        if (run.Checkpoint.AwaitingDecision is not { } pending) return true;
        var events = new List<OperationAudit>();
        var next = GateOrder(run.Definition, run.Checkpoint, pending, now, events);
        changed = events.Count > 0;
        return !changed || store.CommitRun(run, next with { UpdatedAtUtc = now }, events);
    }

    private bool CanEnter(StrategyRunDefinition definition, StrategyRunCheckpoint state, PaperPosition position, double price)
    {
        var limits = strategies.LoadOptions();
        var equity = PaperExecution.Equity(definition.Target.Instrument, definition.Policy, position, price);
        var automatic = state.Authorization is not null;
        return state.State == "running" && !limits.KillSwitch &&
            (!automatic || state.Authorization!.ExpiresAtUtc > clock.GetUtcNow() &&
                (researchSettings is null || researchSettings.Load() is { Analyze: true, AutomatePaper: true })) &&
            position.Drawdown <= definition.Policy.MaximumDrawdown
            && equity - position.DayStartEquity > -limits.DailyLossFor(definition.Target.Instrument);
    }

    private async Task<IStrategyWorkerSession> SessionAsync(StrategyRunDefinition definition, CancellationToken token)
    {
        if (_sessions.TryGetValue(definition.Id, out var existing)) return existing;
        var pinned = store.Draft(definition.DraftId);
        if (pinned is null || pinned.Value.Draft.SourceHash != definition.SourceHash ||
            RoslynScriptRunner.ComputeHash(pinned.Value.Source) != definition.SourceHash)
            throw new InvalidOperationException("운용 중인 불변 전략의 체크섬이 일치하지 않습니다.");
        var session = await workers.OpenAsync(token).ConfigureAwait(false);
        try
        {
            var compiled = await session.CompileAsync(pinned.Value.Source, token).ConfigureAwait(false);
            if (!compiled.Ok) throw new InvalidOperationException(string.Join(Environment.NewLine, compiled.Diagnostics));
            _sessions[definition.Id] = session;
            return session;
        }
        catch { session.Dispose(); throw; }
    }

    internal void RemoveInactive(IReadOnlySet<Guid> active)
    {
        foreach (var id in _sessions.Keys)
            if (!active.Contains(id)) RemoveSession(id);
    }

    private void RemoveSession(Guid id)
    {
        if (_sessions.TryRemove(id, out var session)) session.Dispose();
    }

    private void RecordCorrection(StrategyRun run, WorkerBar bar, DateTimeOffset now)
    {
        var key = $"correction/{bar.OpensAtUtc.UtcTicks}/{RoslynScriptRunner.ComputeHash(ResearchJson.Write(bar))}";
        if (store.HasOperationEvent(run.Definition.Id, key)) return;
        store.CommitRun(run, run.Checkpoint with { Detail = "처리한 봉 정정 감지 · 기존 신호 보존", Gaps = run.Checkpoint.Gaps + 1 },
            [Audit(key, "correction", now, bar, null, "corrected")]);
    }

    private static bool IsIntradayGap(StrategyRunDefinition definition, WorkerBar? previous, WorkerBar latest)
    {
        if (previous is null || definition.Target.Interval == "1d") return false;
        var gap = latest.OpensAtUtc - previous.ClosesAtUtc;
        return gap > TimeSpan.Zero && gap <= TimeSpan.FromMinutes(30);
    }

    private static string BarKey(WorkerBar bar) => $"bar/{bar.OpensAtUtc.UtcTicks}";
    private static OperationAudit Audit(string key, string kind, DateTimeOffset now, WorkerBar? bar, string? action,
        string status, long quantity = 0, Guid? orderId = null, string? detail = null) =>
        new(Guid.NewGuid(), key, kind, now, bar?.OpensAtUtc, action, status, quantity, OrderId: orderId, Detail: detail);

    public void Dispose()
    {
        foreach (var id in _sessions.Keys) RemoveSession(id);
    }
}
