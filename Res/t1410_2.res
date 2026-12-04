BEGIN_FUNCTION_MAP
.Func, 초저유동성조회(t1410), t1410, attr, block, headtype=A;
	BEGIN_DATA_MAP
	t1410InBlock,기본입력,input;
	begin
		구분(0:전체1:코스피2:코스닥)    , gubun         , gubun         , char    , 1;
		종목코드_CTS                    , cts_shcode    , cts_shcode    , char    , 6;
		종목구분(0:초저유동성1:저PBR)   , jong_gbn      , jong_gbn      , char    , 1;
	end
	t1410OutBlock,출력,output;
	begin
		종목코드_CTS                    , cts_shcode    , cts_shcode    , char    , 6;
	end
	t1410OutBlock1,출력1,output,occurs;
	begin
		한글명                          , hname         , hname         , char    , 20;
		현재가                          , price         , price         , long    , 8;
		전일대비구분                    , sign          , sign          , char    , 1;
		전일대비                        , change        , change        , long    , 8;
		등락율                          , diff          , diff          , double  , 6.2;
		누적거래량                      , volume        , volume        , long    , 12;
		종목코드                        , shcode        , shcode        , char    , 6;
	end
	END_DATA_MAP
END_FUNCTION_MAP
