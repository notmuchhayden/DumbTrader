// 60초 추세 안의 10초 되돌림이 1초 반등으로 전환되고 체결 방향이 회복될 때만 진입합니다.
// 보유 중 추세 상실 또는 진입 당시 눌림 구간 이탈 시 반대 방향은 청산만 뜻합니다.
return s.Side == 1 ? (s.Price < s.Level || s.Return60 <= 0 ? -1 : 0)
    : s.Side == -1 ? (s.Price > s.Level || s.Return60 >= 0 ? 1 : 0)
    : s.UnknownRatio > 0.2m || s.SpreadTicks > 1 ? 0
    : s.Return60 > 0 && s.Return10 < 0 && s.Return1 > 0 && s.Pressure > 0 && s.Imbalance > 0 ? 1
    : s.Return60 < 0 && s.Return10 > 0 && s.Return1 < 0 && s.Pressure < 0 && s.Imbalance < 0 ? -1
    : 0;
