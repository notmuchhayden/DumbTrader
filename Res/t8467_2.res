BEGIN_FUNCTION_MAP
.Func, 지수선물마스터조회API용_9자리(t8467), t8467, block, headtype=A;
	BEGIN_DATA_MAP
	t8467InBlock,기본입력,input;
	begin
		구분(V:변동성S:섹터Q:코스닥150)    , gubun         , gubun         , char          , 1;
	end
	t8467OutBlock,주식종목마스터,output,occurs;
	begin
		종목명                             , hname         , hname         , char          , 20;
		단축코드                           , shcode        , shcode        , char          , 8;
		확장코드                           , expcode       , expcode       , char          , 12;
		상한가                             , uplmtprice    , uplmtprice    , double        , 9.2;
		하한가                             , dnlmtprice    , dnlmtprice    , double        , 9.2;
		전일종가                           , jnilclose     , jnilclose     , double        , 9.2;
		전일고가                           , jnilhigh      , jnilhigh      , double        , 9.2;
		전일저가                           , jnillow       , jnillow       , double        , 9.2;
		기준가                             , recprice      , recprice      , double        , 9.2;
	end
	END_DATA_MAP
END_FUNCTION_MAP
