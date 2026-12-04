BEGIN_FUNCTION_MAP
.Func, 기간별주가_9자리(t2214), t2214, attr, block, headtype=A;
	BEGIN_DATA_MAP
	t2214InBlock,기본입력,input;
	begin
		단축코드          , shcode         , shcode         , char      , 8;
		선물최근월물      , futcheck       , futcheck       , char      , 1;
		날짜              , date           , date           , char      , 8;
		CTS종목코드       , cts_code       , cts_code       , char      , 8;
		전종목만기일      , lastdate       , lastdate       , char      , 8;
		조회요청건수      , cnt            , cnt            , long      , 3;
	end
	t2214OutBlock,출력,output;
	begin
		날짜              , date           , date           , char      , 8;
		CTS종목코드       , cts_code       , cts_code       , char      , 8;
		전종목만기일      , lastdate       , lastdate       , char      , 8;
		최근월선물여부    , nowfutyn       , nowfutyn       , char      , 1;
	end
	t2214OutBlock1,출력1,output,occurs;
	begin
		날짜              , date           , date           , char      , 8;
		시가              , open           , open           , double    , 9.2;
		고가              , high           , high           , double    , 9.2;
		저가              , low            , low            , double    , 9.2;
		종가              , close          , close          , double    , 9.2;
		전일대비구분      , sign           , sign           , char      , 1;
		전일대비          , change         , change         , double    , 9.2;
		등락율            , diff           , diff           , double    , 6.2;
		거래량            , volume         , volume         , long      , 12;
		거래증가율        , diff_vol       , diff_vol       , double    , 10.2;
		미결수량          , openyak        , openyak        , long      , 8;
		미결증감          , openyakupdn    , openyakupdn    , long      , 8;
		거래대금          , value          , value          , double    , 12;
	end
	END_DATA_MAP
END_FUNCTION_MAP
