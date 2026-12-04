BEGIN_FUNCTION_MAP
    .Func,KRX야간파생 주문/체결내역 조회,CCENQ30100,SERVICE=CCENQ30100,headtype=B,CREATOR=이민우,CREDATE=2024-11-22 16:44:40;
    BEGIN_DATA_MAP    
    	CCENQ30100InBlock1,In(*EMPTY*),input;
	begin
		레코드갯수, RecCnt, RecCnt, long, 5
		계좌번호, AcntNo, AcntNo, char, 20;
		입력비밀번호, InptPwd, InptPwd, char, 8;
		조회시작일, QrySrtDt, QrySrtDt, char, 8;
		조회종료일, QryEndDt, QryEndDt, char, 8;
		선물옵션분류코드, FnoClssCode, FnoClssCode, char, 2;
		상품군코드, PrdgrpCode, PrdgrpCode, char, 2;
		체결구분, PrdtExecTpCode, PrdtExecTpCode, char, 1;
		정렬순서구분, StnlnSeqTp, StnlnSeqTp, char, 1;
		시장구분코드, MktTpCode, MktTpCode, char, 1;
		통신매체코드, CommdaCode, CommdaCode, char, 2;
		선물옵션종목번호, FnoIsuNo, FnoIsuNo, char, 12;
		선물옵션거래유형코드, FnoTrdPtnCode, FnoTrdPtnCode, char, 2;
		그룹ID, GrpId, GrpId, char, 20;
		사용자ID, UserId, UserId, char, 16;
		시작주문번호2, SrtOrdNo2, SrtOrdNo2, long, 10;
	end
    	CCENQ30100OutBlock1,In(*EMPTY*),output;
	begin
		레코드갯수, RecCnt, RecCnt, long, 5
		계좌번호, AcntNo, AcntNo, char, 20;
		입력비밀번호, InptPwd, InptPwd, char, 8;
		조회시작일, QrySrtDt, QrySrtDt, char, 8;
		조회종료일, QryEndDt, QryEndDt, char, 8;
		선물옵션분류코드, FnoClssCode, FnoClssCode, char, 2;
		상품군코드, PrdgrpCode, PrdgrpCode, char, 2;
		체결구분, PrdtExecTpCode, PrdtExecTpCode, char, 1;
		정렬순서구분, StnlnSeqTp, StnlnSeqTp, char, 1;
		시장구분코드, MktTpCode, MktTpCode, char, 1;
		통신매체코드, CommdaCode, CommdaCode, char, 2;
		선물옵션종목번호, FnoIsuNo, FnoIsuNo, char, 12;
		선물옵션거래유형코드, FnoTrdPtnCode, FnoTrdPtnCode, char, 2;
		그룹ID, GrpId, GrpId, char, 20;
		사용자ID, UserId, UserId, char, 16;
		시작주문번호2, SrtOrdNo2, SrtOrdNo2, long, 10;
	end
	CCENQ30100OutBlock2,Out(*EMPTY*),output;
	begin
		레코드갯수, RecCnt, RecCnt, long, 5
		계좌명, AcntNm, AcntNm, char, 40;
		선물주문수량, FutsOrdQty, FutsOrdQty, long, 16;
		선물체결수량, FutsExecQty, FutsExecQty, long, 16;
		옵션주문수량, OptOrdQty, OptOrdQty, long, 16;
		옵션체결수량, OptExecQty, OptExecQty, long, 16;
	end
	CCENQ30100OutBlock3,Out1(*EMPTY*),output,occurs;
	begin
		주문일, OrdDt, OrdDt, char, 8;
		주문번호, OrdNo, OrdNo, long, 10;
		원주문번호, OrgOrdNo, OrgOrdNo, long, 10;
		주문시각, OrdTime, OrdTime, char, 9;
		선물옵션종목번호, FnoIsuNo, FnoIsuNo, char, 12;
		종목명, IsuNm, IsuNm, char, 40;
		매매구분, BnsTpNm, BnsTpNm, char, 10;
		정정취소구분명, MrcTpNm, MrcTpNm, char, 10;
		선물옵션호가유형코드, FnoOrdprcPtnCode, FnoOrdprcPtnCode, char, 2;
		선물옵션호가유형명, FnoOrdprcPtnNm, FnoOrdprcPtnNm, char, 40;
		선물옵션주문가격, FnoOrdPrc, FnoOrdPrc, double, 27.8;
		주문수량, OrdQty, OrdQty, long, 16;
		주문구분명, OrdTpNm, OrdTpNm, char, 10;
		체결구분명, ExecTpNm, ExecTpNm, char, 10;
		선물옵션체결가, FnoExecPrc, FnoExecPrc, double, 27.8;
		체결수량, ExecQty, ExecQty, long, 16;
		약정시각, CtrctTime, CtrctTime, char, 9;
		약정번호, CtrctNo, CtrctNo, long, 10;
		체결번호, ExecNo, ExecNo, long, 10;
		매매손익금액, BnsplAmt, BnsplAmt, long, 16;
		미체결수량, UnercQty, UnercQty, long, 16;
		사용자ID, UserId, UserId, char, 16;
		시장분류코드명, MktClssCodeNm, MktClssCodeNm, char, 40;
		통신매체코드, CommdaCode, CommdaCode, char, 2;
		통신매체코드명, CommdaCodeNm, CommdaCodeNm, char, 40;
		IP주소, IpAddr, IpAddr, char, 16;
		거래유형구분, TrdPtnTpNm, TrdPtnTpNm, char, 20;
		그룹ID, GrpId, GrpId, char, 20;
	end
    END_DATA_MAP
END_FUNCTION_MAP
