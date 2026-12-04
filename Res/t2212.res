BEGIN_FUNCTION_MAP
.Func, 선물옵션시간대별체결조회_9자리(t2212), t2212, attr, block, headtype=A;
	BEGIN_DATA_MAP
	t2212InBlock,기본입력,input;
	begin
		단축코드              , focode          , focode          , char      , 8;
		특이거래량            , cvolume         , cvolume         , long      , 12;
		시작시간              , stime           , stime           , char      , 4;
		종료시간              , etime           , etime           , char      , 4;
		시간CTS               , cts_time        , cts_time        , char      , 10;
	end
	t2212OutBlock,출력,output;
	begin
		시간CTS               , cts_time        , cts_time        , char      , 10;
	end
	t2212OutBlock1,출력1,output,occurs;
	begin
		시간                  , chetime         , chetime         , char      , 10;
		현재가                , price           , price           , double    , 9.2;
		전일대비구분          , sign            , sign            , char      , 1;
		전일대비              , change          , change          , double    , 9.2;
		체결수량              , cvolume         , cvolume         , long      , 8;
		체결강도              , chdegree        , chdegree        , double    , 8.2;
		매도호가              , offerho         , offerho         , double    , 9.2;
		매수호가              , bidho           , bidho           , double    , 9.2;
		거래량                , volume          , volume          , double    , 12;
		미결수량              , openyak         , openyak         , long      , 8;
		미결전일증감          , jnilopenupdn    , jnilopenupdn    , long      , 8;
		이론BASIS             , ibasis          , ibasis          , double    , 9.2;
		시장BASIS             , sbasis          , sbasis          , double    , 9.2;
		괴리율                , kasis           , kasis           , double    , 6.2;
		거래대금              , value           , value           , double    , 12;
		미결직전증감          , j_openupdn      , j_openupdn      , long      , 8;
		누적매수체결량        , n_msvolume      , n_msvolume      , double    , 12;
		누적매도체결량        , n_mdvolume      , n_mdvolume      , double    , 12;
		누적순매수체결량      , s_msvolume      , s_msvolume      , double    , 12;
		누적매수체결건수      , n_mschecnt      , n_mschecnt      , long      , 8;
		누적매도체결건수      , n_mdchecnt      , n_mdchecnt      , long      , 8;
		누적순매수체결건수    , s_mschecnt      , s_mschecnt      , long      , 8;
	end
	END_DATA_MAP
END_FUNCTION_MAP
