BEGIN_FUNCTION_MAP
.Func, KRX파생야간_옵션전광판(API용)(t8460), t8460, attr, block, headtype=A;
	BEGIN_DATA_MAP
	t8460InBlock,기본입력,input;
	begin
		월물(혹은주물WN)          , yyyymm       , yyyymm       , char      , 6;
		구분(M:미니G:원지수Q:코스닥W:위클리)    , gubun          , gubun          , char      , 1;
	end
	t8460OutBlock,출력,output;
	begin
		근월물현재가              , gmprice      , gmprice      , double    , 6.2;
		근월물전일대비구분        , gmsign       , gmsign       , char      , 1;
		근월물전일대비            , gmchange     , gmchange     , double    , 6.2;
		근월물등락율              , gmdiff       , gmdiff       , double    , 6.2;
		근월물거래량              , gmvolume     , gmvolume     , long      , 12;
		근월물선물코드            , gmshcode     , gmshcode     , char      , 8;
	end
	t8460OutBlock1,출력1,output,occurs;
	begin
		행사가                    , actprice     , actprice     , double    , 6.2;
		콜옵션코드                , optcode      , optcode      , char      , 8;
		현재가                    , price        , price        , double    , 6.2;
		전일대비구분              , sign         , sign         , char      , 1;
		전일대비                  , change       , change       , double    , 6.2;
		등락율                    , diff         , diff         , double    , 6.2;
		거래량                    , volume       , volume       , long      , 12;
		매도호가                  , offerho1     , offerho1     , double    , 6.2;
		매수호가                  , bidho1       , bidho1       , double    , 6.2;
		체결량                    , cvolume      , cvolume      , long      , 12;
		내재가치                  , impv         , impv         , double    , 6.2;
		시간가치                  , timevl       , timevl       , double    , 6.2;
		매도잔량                  , offerrem1    , offerrem1    , long      , 12;
		매수잔량                  , bidrem1      , bidrem1      , long      , 12;
		시가                      , open         , open         , double    , 6.2;
		고가                      , high         , high         , double    , 6.2;
		저가                      , low          , low          , double    , 6.2;
		ATM구분                   , atmgubun     , atmgubun     , char      , 1;
		지수환산                  , jisuconv     , jisuconv     , double    , 10.2;
	end
	t8460OutBlock2,출력2,output,occurs;
	begin
		행사가                    , actprice     , actprice     , double    , 6.2;
		풋옵션코드                , optcode      , optcode      , char      , 8;
		현재가                    , price        , price        , double    , 6.2;
		전일대비구분              , sign         , sign         , char      , 1;
		전일대비                  , change       , change       , double    , 6.2;
		등락율                    , diff         , diff         , double    , 6.2;
		거래량                    , volume       , volume       , long      , 12;
		매도호가                  , offerho1     , offerho1     , double    , 6.2;
		매수호가                  , bidho1       , bidho1       , double    , 6.2;
		체결량                    , cvolume      , cvolume      , long      , 12;
		내재가치                  , impv         , impv         , double    , 6.2;
		시간가치                  , timevl       , timevl       , double    , 6.2;
		매도잔량                  , offerrem1    , offerrem1    , long      , 12;
		매수잔량                  , bidrem1      , bidrem1      , long      , 12;
		시가                      , open         , open         , double    , 6.2;
		고가                      , high         , high         , double    , 6.2;
		저가                      , low          , low          , double    , 6.2;
		ATM구분                   , atmgubun     , atmgubun     , char      , 1;
		지수환산                  , jisuconv     , jisuconv     , double    , 10.2;
	end
	END_DATA_MAP
END_FUNCTION_MAP
