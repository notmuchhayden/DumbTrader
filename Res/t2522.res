BEGIN_FUNCTION_MAP
.Func, 주식선물기초자산조회(t2522), t2522, attr, block, headtype=A;
	BEGIN_DATA_MAP
	t2522InBlock,기본입력,input;
	begin
		Dummy                  , dummy            , dummy            , char      , 1;
	end
	t2522OutBlock,출력,output;
	begin
		건수                   , cnt              , cnt              , long      , 5;
	end
	t2522OutBlock1,출력1,output,occurs;
	begin
		기초자산명             , bsc_asts_nm      , bsc_asts_nm      , char      , 40;
		기초자산종목코드       , bsc_asts_is_cd   , bsc_asts_is_cd   , char      , 6;
		기초자산ID             , bsc_asts_id      , bsc_asts_id      , char      , 3;
		최근월물종목코드       , nmc_is_shrt_cd   , nmc_is_shrt_cd   , char      , 8;
	end
	END_DATA_MAP
END_FUNCTION_MAP
