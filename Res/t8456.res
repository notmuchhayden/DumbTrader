BEGIN_FUNCTION_MAP
.Func, KRX파생야간_시세조회(API용)(t8456), t8456, attr, block, headtype=A;
	BEGIN_DATA_MAP
	t8456InBlock,기본입력,input;
	begin
		단축코드                      , focode            , focode            , char      , 8;
	end
	t8456OutBlock,출력,output;
	begin
		한글명                        , hname             , hname             , char      , 20;
		현재가                        , price             , price             , double    , 6.2;
		전일대비구분                  , sign              , sign              , char      , 1;
		전일대비                      , change            , change            , double    , 6.2;
		전일종가                      , jnilclose         , jnilclose         , double    , 6.2;
		등락율                        , diff              , diff              , double    , 6.2;
		거래량                        , volume            , volume            , long      , 12;
		거래대금                      , value             , value             , long      , 12;
		시가                          , open              , open              , double    , 6.2;
		고가                          , high              , high              , double    , 6.2;
		저가                          , low               , low               , double    , 6.2;
		기준가                        , recprice          , recprice          , double    , 6.2;
		이론가                        , theoryprice       , theoryprice       , double    , 6.2;
		행사가                        , actprice          , actprice          , double    , 6.2;
		내재가치                      , impv              , impv              , double    , 6.2;
		시간가치                      , timevl            , timevl            , double    , 6.2;
		KOSPI200지수                  , kospijisu         , kospijisu         , double    , 6.2;
		KOSPI200전일대비구분          , kospisign         , kospisign         , char      , 1;
		KOSPI200전일대비              , kospichange       , kospichange       , double    , 6.2;
		KOSPI200등락율                , kospidiff         , kospidiff         , double    , 6.2;
		야간선물최근월현재가          , cmeprice          , cmeprice          , double    , 6.2;
		야간선물최근월전일대비구분    , cmesign           , cmesign           , char      , 1;
		야간선물최근월전일대비        , cmechange         , cmechange         , double    , 6.2;
		야간선물최근월등락율          , cmediff           , cmediff           , double    , 6.2;
		야간선물최근월종목코드        , cmefocode         , cmefocode         , char      , 8;
		정규장적용상한가              , uplmtprice        , uplmtprice        , double    , 6.2;
		정규장적용하한가              , dnlmtprice        , dnlmtprice        , double    , 6.2;
		단축코드                      , focode            , focode            , char      , 8;
		예상체결가(옵션만제공)        , yeprice           , yeprice           , double    , 6.2;
		전일대비구분(옵션만제공)      , ysign             , ysign             , char      , 1;
		전일대비(옵션만제공)          , ychange           , ychange           , double    , 6.2;
		등락율(옵션만제공)            , ydiff             , ydiff             , double    , 6.2;
		단일가호가여부(옵션만제공)    , danhochk          , danhochk          , char      , 1;
		전일거래량                    , jnilvolume        , jnilvolume        , long      , 12;
		전일거래대금                  , jnilvalue         , jnilvalue         , long      , 12;
		정규장3단계상한가             , uplmtprice_3rd    , uplmtprice_3rd    , double    , 6.2;
		정규장3단계하한가             , dnlmtprice_3rd    , dnlmtprice_3rd    , double    , 6.2;
		야간장_적용상한가             , ndv_uplmtprice    , ndv_uplmtprice    , double    , 6.2;
		야간장_적용하한가             , ndv_dnlmtprice    , ndv_dnlmtprice    , double    , 6.2;
		야간장_실시간상한가           , ndv_rt_uplmtprice , ndv_rt_uplmtprice , double    , 6.2;
		야간장_실시간하한가           , ndv_rt_dnlmtprice , ndv_rt_dnlmtprice , double    , 6.2;
	end
	END_DATA_MAP
END_FUNCTION_MAP
