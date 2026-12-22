/* 국내주식 모의투자 전용. 직전 10개 연속 1분봉 고점 돌파와 거래량을 확인한다.
 * 직전 3봉 저가와 1% 손실선 중 높은 가격을 초기 보호선으로 사용한다.
 * 보유 중에는 자료가 끊겨도 호스트의 보호 주문을 유지한다.
 */
if (!IsStock || Bars.Length < 11) return WaitForEntry("1분봉 11개 대기");
var window = Bars.Skip(Bars.Length-11).ToArray();
var last = window[10];
var high = window.Take(10).Max(b=>b.High);
var low = window.Skip(7).Take(3).Min(b=>b.Low);
Trace("10분 고점",StrategyTraceKind.Step,high);
Trace("3분 지지",StrategyTraceKind.Step,low);
var time = last.ClosedAt.ToOffset(TimeSpan.FromHours(9)).TimeOfDay;
if (LongQuantity>0 && SellableQuantity>0 && PendingSell==0 &&
    (last.Close<low || time>=new TimeSpan(15,10,0))) return ExitLong(tag:"minute-breakout-exit");
if (!CanEnterLong || LongQuantity!=0 || ShortQuantity!=0 || PendingBuy!=0 || PendingSell!=0) return null;
if (time<new TimeSpan(9,11,0) || time>=new TimeSpan(15,10,0) ||
    window.Where((b,i)=>b.ClosedAt!=last.ClosedAt.AddMinutes(i-10) || b.Volume<=0 || b.Low<=0).Any())
    return WaitForEntry("정규장 연속 1분봉 대기");
if (SpreadPercent is null or >0.25m) return WaitForEntry("호가 확인 또는 스프레드 축소 대기");
var avg = window.Take(10).Average(b=>(decimal)b.Volume);
var stop = Math.Max(low,last.Close*0.99m);
if (last.Close<=high || last.Close<=last.Open || Math.Max(last.Close,BuyLimit)>high*1.006m ||
    last.Volume<avg*1.5m || BuyLimit<=stop || BuyLimit<=high)
    return WaitForEntry("거래량 동반 고점 돌파 대기");
return EnterLong(stopLossPrice:stop,trailingStopPercent:1m,allocationHint:0.5m,tag:"minute-breakout-entry");
