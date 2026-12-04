BEGIN_FUNCTION_MAP
.Func, 선물옵션틱분별체결조회챠트_9자리(t2216), t2216, attr, block, headtype=A;
	BEGIN_DATA_MAP
	t2216InBlock,기본입력,input;
	begin
		단축코드              , focode         , focode         , char      , 8;
		챠트구분              , cgubun         , cgubun         , char      , 1;
		분구분                , bgubun         , bgubun         , long      , 3;
		조회건수              , cnt            , cnt            , long      , 3;
		시간대(D/N/U)         , tm_rng         , tm_rng         , char      , 1;
	end
	t2216OutBlock1,출력1,output,occurs;
	begin
		시간                  , chetime        , chetime        , char      , 10;
		현재가                , price          , price          , double    , 9.2;
		전일대비구분          , sign           , sign           , char      , 1;
		전일대비              , change         , change         , double    , 9.2;
		시가                  , open           , open           , double    , 9.2;
		고가                  , high           , high           , double    , 9.2;
		저가                  , low            , low            , double    , 9.2;
		거래량                , volume         , volume         , double    , 12;
		거래대금              , value          , value          , double    , 12;
		미결수량              , openyak        , openyak        , long      , 8;
		미결증감              , openupdn       , openupdn       , long      , 8;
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
