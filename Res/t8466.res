BEGIN_FUNCTION_MAP
.Func, 선물/옵션챠트_9자리(일주월)(t8466), t8466, attr, block, headtype=A;
	BEGIN_DATA_MAP
	t8466InBlock,기본입력,input;
	begin
		단축코드                              , shcode       , shcode       , char      , 8;
		주기구분(2:일3:주4:월)                , gubun        , gubun        , char      , 1;
		요청건수(최대-압축:2000비압축:500)    , qrycnt       , qrycnt       , long      , 4;
		시작일자                              , sdate        , sdate        , char      , 8;
		종료일자                              , edate        , edate        , char      , 8;
		연속일자                              , cts_date     , cts_date     , char      , 8;
		압축여부(Y:압축N:비압축)              , comp_yn      , comp_yn      , char      , 1;
	end
	t8466OutBlock,출력,output;
	begin
		단축코드                              , shcode       , shcode       , char      , 8;
		전일시가                              , jisiga       , jisiga       , double    , 9.2;
		전일고가                              , jihigh       , jihigh       , double    , 9.2;
		전일저가                              , jilow        , jilow        , double    , 9.2;
		전일종가                              , jiclose      , jiclose      , double    , 9.2;
		전일거래량                            , jivolume     , jivolume     , long      , 12;
		당일시가                              , disiga       , disiga       , double    , 9.2;
		당일고가                              , dihigh       , dihigh       , double    , 9.2;
		당일저가                              , dilow        , dilow        , double    , 9.2;
		당일종가                              , diclose      , diclose      , double    , 9.2;
		상한가                                , highend      , highend      , double    , 9.2;
		하한가                                , lowend       , lowend       , double    , 9.2;
		연속일자                              , cts_date     , cts_date     , char      , 8;
		장시작시간(HHMMSS)                    , s_time       , s_time       , char      , 6;
		장종료시간(HHMMSS)                    , e_time       , e_time       , char      , 6;
		동시호가처리시간(MM:분)               , dshmin       , dshmin       , char      , 2;
		레코드카운트                          , rec_count    , rec_count    , long      , 7;
	end
	t8466OutBlock1,출력1,output,occurs;
	begin
		날짜                                  , date         , date         , char      , 8;
		시가                                  , open         , open         , double    , 9.2;
		고가                                  , high         , high         , double    , 9.2;
		저가                                  , low          , low          , double    , 9.2;
		종가                                  , close        , close        , double    , 9.2;
		누적거래량                            , jdiff_vol    , jdiff_vol    , long      , 12;
		거래대금                              , value        , value        , long      , 12;
		미결제약정                            , openyak      , openyak      , long      , 12;
	end
	END_DATA_MAP
END_FUNCTION_MAP
