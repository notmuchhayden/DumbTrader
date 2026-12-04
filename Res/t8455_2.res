BEGIN_FUNCTION_MAP
.Func, KRX야간파생 마스터조회(API용)(t8455), t8455, block, headtype=A;
	BEGIN_DATA_MAP
	t8455InBlock,기본입력,input;
	begin
		구분                        , gubun        , gubun        , char         , 3;
	end
	t8455OutBlock,야간시장마스터,output,occurs;
	begin
		종목명                      , hname        , hname        , char         , 20;
		종목코드                    , shcode       , shcode       , char         , 8;
		표준코드                    , expcode      , expcode      , char         , 12;
		거래승수                    , tradeunit    , tradeunit    , double       , 21.8;
		ATM구분(1:ATM2:ITM3:OTM)    , atmgb        , atmgb        , char         , 1;
	end
	END_DATA_MAP
END_FUNCTION_MAP
