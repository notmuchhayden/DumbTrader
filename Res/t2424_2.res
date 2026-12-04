BEGIN_FUNCTION_MAP
.Func, 미결제약정추이_9자리(t2424), t2424, attr, block, headtype=A;
	BEGIN_DATA_MAP
	t2424InBlock,기본입력,input;
	begin
		종목코드                    , focode          , focode          , char      , 8;
		분일구분                    , bdgubun         , bdgubun         , char      , 1;
		N분                         , nmin            , nmin            , long      , 3;
		당일연결구분                , tcgubun         , tcgubun         , char      , 1;
		조회건수                    , cnt             , cnt             , long      , 4;
		시간대(D/N/U)               , tm_rng          , tm_rng          , char      , 1;
	end
	t2424OutBlock,출력,output;
	begin
		현재가                      , price           , price           , double    , 9.2;
		전일대비구분                , sign            , sign            , char      , 1;
		전일대비                    , change          , change          , double    , 9.2;
		등락율                      , diff            , diff            , double    , 6.2;
		체결수량                    , cvolume         , cvolume         , long      , 8;
		누적거래량                  , volume          , volume          , double    , 15;
		미결제수량                  , openyak         , openyak         , long      , 8;
	end
	t2424OutBlock1,출력1,output,occurs;
	begin
		일자시간                    , dt              , dt              , char      , 14;
		시가                        , open            , open            , double    , 9.2;
		고가                        , high            , high            , double    , 9.2;
		저가                        , low             , low             , double    , 9.2;
		종가                        , close           , close           , double    , 9.2;
		미결제시량                  , openopenyak     , openopenyak     , long      , 8;
		미결제고량                  , highopenyak     , highopenyak     , long      , 8;
		미결제저량                  , lowopenyak      , lowopenyak      , long      , 8;
		미결제종량                  , closeopenyak    , closeopenyak    , long      , 8;
		미결증감                    , openupdn        , openupdn        , long      , 8;
	end
	END_DATA_MAP
END_FUNCTION_MAP
