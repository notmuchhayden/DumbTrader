BEGIN_FUNCTION_MAP
    .Func,KRX야간파생 잔고조회,CCENQ90200,SERVICE=CCENQ90200,headtype=B,CREATOR=이민우,CREDATE=2025-04-28 15:01:56;
    BEGIN_DATA_MAP    
    	CCENQ90200InBlock1,In(*EMPTY*),input;
	begin
		레코드갯수, RecCnt, RecCnt, long, 5
		계좌번호, AcntNo, AcntNo, char, 20;
		입력비밀번호, InptPwd, InptPwd, char, 8;
		잔고평가구분, BalEvalTp, BalEvalTp, char, 1;
		선물가격평가구분, FutsPrcEvalTp, FutsPrcEvalTp, char, 1;
	end
    	CCENQ90200OutBlock1,In(*EMPTY*),output;
	begin
		레코드갯수, RecCnt, RecCnt, long, 5
		계좌번호, AcntNo, AcntNo, char, 20;
		입력비밀번호, InptPwd, InptPwd, char, 8;
		잔고평가구분, BalEvalTp, BalEvalTp, char, 1;
		선물가격평가구분, FutsPrcEvalTp, FutsPrcEvalTp, char, 1;
	end
	CCENQ90200OutBlock2,Out(*EMPTY*),output;
	begin
		레코드갯수, RecCnt, RecCnt, long, 5
		계좌명, AcntNm, AcntNm, char, 40;
		평가예탁금총액, EvalDpsamtTotamt, EvalDpsamtTotamt, long, 15;
		현금평가예탁금액, MnyEvalDpstgAmt, MnyEvalDpstgAmt, long, 15;
		예탁금총액, DpsamtTotamt, DpsamtTotamt, long, 16;
		예탁현금, DpstgMny, DpstgMny, long, 16;
		예탁대용, DpstgSubst, DpstgSubst, long, 16;
		인출가능총금액, PsnOutAbleTotAmt, PsnOutAbleTotAmt, long, 15;
		인출가능현금액, PsnOutAbleCurAmt, PsnOutAbleCurAmt, long, 16;
		인출가능대용금액, PsnOutAbleSubstAmt, PsnOutAbleSubstAmt, long, 16;
		주문가능총금액, OrdAbleTotAmt, OrdAbleTotAmt, long, 15;
		현금주문가능금액, MnyOrdAbleAmt, MnyOrdAbleAmt, long, 16;
		위탁증거금총액, CsgnMgnTotamt, CsgnMgnTotamt, long, 16;
		현금위탁증거금액, MnyCsgnMgn, MnyCsgnMgn, long, 16;
		유지증거금총액, MtmgnTotamt, MtmgnTotamt, long, 15;
		현금유지증거금액, MnyMaintMgn, MnyMaintMgn, long, 16;
		평가금액합계, EvalAmtSum, EvalAmtSum, long, 17;
		미수연체료, RcvblOdpnt, RcvblOdpnt, long, 16;
		추가증거금총액, AddMgnTotamt, AddMgnTotamt, long, 15;
		평가손익합계, EvalPnlSum, EvalPnlSum, long, 15;
		미수금액, RcvblAmt, RcvblAmt, long, 16;
		현금추가증거금액, MnyAddMgn, MnyAddMgn, long, 16;
		선물평가손익금액, FutsEvalPnlAmt, FutsEvalPnlAmt, long, 16;
		옵션평가손익금액, OptEvalPnlAmt, OptEvalPnlAmt, long, 16;
		옵션평가금액, OptEvalAmt, OptEvalAmt, long, 16;
	end
	CCENQ90200OutBlock3,Out2(*EMPTY*),output,occurs;
	begin
		선물옵션종목번호, FnoIsuNo, FnoIsuNo, char, 12;
		종목명, IsuNm, IsuNm, char, 40;
		매매구분, BnsTpCode, BnsTpCode, char, 1;
		매매구분, BnsTpNm, BnsTpNm, char, 10;
		미결제수량, UnsttQty, UnsttQty, long, 16;
		평균가, FnoAvrPrc, FnoAvrPrc, double, 19.8;
		선물옵션현재가, FnoNowPrc, FnoNowPrc, double, 27.8;
		선물옵션대비가, FnoCmpPrc, FnoCmpPrc, double, 27.8;
		평가손익, EvalPnl, EvalPnl, long, 16;
		손익율, PnlRat, PnlRat, double, 18.6;
		선물옵션거래단위금액, FnoTrdUnitAmt, FnoTrdUnitAmt, double, 19.8;
		평가금액, EvalAmt, EvalAmt, long, 16;
		평가비율, EvalRat, EvalRat, double, 7.2;
		매매손익금액, BnsplAmt, BnsplAmt, long, 16;
	end
    END_DATA_MAP
END_FUNCTION_MAP
