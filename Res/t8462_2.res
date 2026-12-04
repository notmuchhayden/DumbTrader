BEGIN_FUNCTION_MAP
.Func, KRX야간파생 투자자기간별(API용), t8462, attr, block, headtype=A;
	BEGIN_DATA_MAP
	t8462InBlock,기본입력,input;
	begin
		시간대(D/N/U)               , tm_rng       , tm_rng       , char    , 1;
		선물옵션구분                , fot_clsf_cd  , fot_clsf_cd  , char    , 1;
		기초자산코드                , bsc_asts_id  , bsc_asts_id  , char    , 3;
		수치구분(1:수치2:누적)      , gubun2       , gubun2       , char    , 1;
		단위구분(1:일2:주3:월)      , gubun3       , gubun3       , char    , 1;
		시작날짜                    , from_date    , from_date    , char    , 8;
		종료날짜                    , to_date      , to_date      , char    , 8;
	end
	t8462OutBlock,기본출력,output;
	begin
		시간대(D/N/U)               , tm_rng       , tm_rng       , char    , 1;
		선물옵션구분                , fot_clsf_cd  , fot_clsf_cd  , char    , 1;
		기초자산코드                , bsc_asts_id  , bsc_asts_id  , char    , 3;
	end
	t8462OutBlock1,출력1,output,occurs;
	begin
		일자                        , date         , date         , char    , 8;
		개인수량                    , sv_08        , sv_08        , long    , 12;
		외국인수량                  , sv_17        , sv_17        , long    , 12;
		기관계수량                  , sv_18        , sv_18        , long    , 12;
		증권수량                    , sv_01        , sv_01        , long    , 12;
		투신수량                    , sv_03        , sv_03        , long    , 12;
		은행수량                    , sv_04        , sv_04        , long    , 12;
		보험수량                    , sv_02        , sv_02        , long    , 12;
		종금수량                    , sv_05        , sv_05        , long    , 12;
		기금수량                    , sv_06        , sv_06        , long    , 12;
		기타수량                    , sv_07        , sv_07        , long    , 12;
		선물수량                    , sv_15        , sv_15        , long    , 12;
		사모펀드수량                , sv_00        , sv_00        , long    , 12;
		개인금액                    , sa_08        , sa_08        , double  , 12;
		외국인금액                  , sa_17        , sa_17        , double  , 12;
		기관계금액                  , sa_18        , sa_18        , double  , 12;
		증권금액                    , sa_01        , sa_01        , double  , 12;
		투신금액                    , sa_03        , sa_03        , double  , 12;
		은행금액                    , sa_04        , sa_04        , double  , 12;
		보험금액                    , sa_02        , sa_02        , double  , 12;
		종금금액                    , sa_05        , sa_05        , double  , 12;
		기금금액                    , sa_06        , sa_06        , double  , 12;
		기타금액                    , sa_07        , sa_07        , double  , 12;
		선물금액                    , sa_15        , sa_15        , double  , 12;
		사모펀드금액                , sa_00        , sa_00        , double  , 12;
	end
	END_DATA_MAP
END_FUNCTION_MAP
