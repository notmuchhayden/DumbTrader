// 한 틱 스프레드에서 잔량 쏠림을 실제 체결 방향과 대조합니다.
// 잔량 우위가 사라지거나 체결 방향이 반전되면 청산합니다.
return s.Side == 1 ? (s.Imbalance <= 0 || s.Pressure < 0 ? -1 : 0)
    : s.Side == -1 ? (s.Imbalance >= 0 || s.Pressure > 0 ? 1 : 0)
    : s.UnknownRatio > 0.1m || s.SpreadTicks > 1 || s.Rate10 < (s.Aggressive == 1 ? 0.6m : 1) ? 0
    : s.Imbalance >= (s.Aggressive == 1 ? 0.3m : 0.4m) && s.Pressure >= 0.3m && s.Return1 > 0 ? 1
    : s.Imbalance <= (s.Aggressive == 1 ? -0.3m : -0.4m) && s.Pressure <= -0.3m && s.Return1 < 0 ? -1
    : 0;
