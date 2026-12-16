// 단타 배정 시 Roslyn이 한 번만 준비합니다. 체결·호가가 바뀔 때 s의 지표로 방향을 결정합니다.
// 1은 상향, -1은 하향, 0은 대기입니다. 수량·주문·세션·시세 검증은 호스트가 담당합니다.
// 보유 후 돌파선 재이탈 또는 수급과 잔량의 동반 반전은 청산 신호입니다.
// 공격적 단타의 주문 검사 중에는 최초 돌파선과 방향을 유지하고 거래량 급감·수급 반전을 검사합니다.
return s.Side == 1 ? (s.Price <= s.Level || s.Pressure < 0 && s.Imbalance < 0 ? -1 : 0)
    : s.Side == -1 ? (s.Price >= s.Level || s.Pressure > 0 && s.Imbalance > 0 ? 1 : 0)
    : s.UnknownRatio > 0.2m ? 0
    : (s.PendingDirection != 0 ? s.Rate10 >= s.ConfirmationRate
        : s.Rate10 > s.PreviousRate20 || s.Aggressive == 1 && s.Rate10 == s.PreviousRate20 && s.Rate10 >= 0.5m)
    ? s.Price > s.BreakoutHigh && s.Pressure > 0 && s.Imbalance > 0 ? 1
    : s.Price < s.BreakoutLow && s.Pressure < 0 && s.Imbalance < 0 ? -1
    : 0
    : 0;
