// 단타 배정 시 Roslyn이 한 번만 준비합니다. 체결·호가가 바뀔 때 s의 지표로 방향을 결정합니다.
// 1은 상향, -1은 하향, 0은 대기입니다. 수량·주문·세션·시세 검증은 호스트가 담당합니다.
// 보유 후 돌파선 재이탈 또는 수급과 잔량의 동반 반전은 청산 신호입니다.
return s.Side == 1 ? (s.Price <= s.Level || s.Pressure < 0 && s.Imbalance < 0 ? -1 : 0)
    : s.Side == -1 ? (s.Price >= s.Level || s.Pressure > 0 && s.Imbalance > 0 ? 1 : 0)
    : s.Rate10 > s.PreviousRate20 && s.UnknownRatio <= 0.2m
    ? s.Price > s.High && s.Pressure > 0 && s.Imbalance > 0 ? 1
    : s.Price < s.Low && s.Pressure < 0 && s.Imbalance < 0 ? -1
    : 0
    : 0;
