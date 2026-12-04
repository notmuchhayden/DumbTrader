BEGIN_FUNCTION_MAP
.Func, KRX야간파생 틱분별조회(API용)(t8461), t8461, attr, block, headtype=A;
	BEGIN_DATA_MAP
	t8461InBlock,기본입력,input;
	begin
		단축코드              , focode         , focode         , char      , 8;
		챠트구분              , cgubun         , cgubun         , char      , 1;
		분구분                , bgubun         , bgubun         , char      , 3;
		조회건수              , cnt            , cnt            , long      , 3;
	end
	t8461OutBlock1,출력1,output,occurs;
	begin
		시간                  , chetime        , chetime        , char      , 10;
		현재가                , price          , price          , double    , 6.2;
		전일대비구분          , sign           , sign           , char      , 1;
		전일대비              , change         , change         , double    , 6.2;
		시가                  , open           , open           , double    , 6.2;
		고가                  , high           , high           , double    , 6.2;
		저가                  , low            , low            , double    , 6.2;
		거래량                , volume         , volume         , double    , 12;
		체결수량              , cvolume        , cvolume        , long      , 8;
		매수순간체결건수      , s_mschecnt     , s_mschecnt     , long      , 8;
		매도순간체결건수      , s_mdchecnt     , s_mdchecnt     , long      , 8;
		순매수순간체결건수    , ss_mschecnt    , ss_mschecnt    , long      , 8;
		매수순간체결량        , s_mschevol     , s_mschevol     , double    , 12;
		매도순간체결량        , s_mdchevol     , s_mdchevol     , double    , 12;
		순매수순간체결량      , ss_mschevol    , ss_mschevol    , double    , 12;
		체결강도(거래량)      , chdegvol       , chdegvol       , double    , 8.2;
		체결강도(건수)        , chdegcnt       , chdegcnt       , double    , 8.2;
	end
	END_DATA_MAP
END_FUNCTION_MAP
