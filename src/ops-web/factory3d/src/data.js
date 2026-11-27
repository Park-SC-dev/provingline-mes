/* ---------- process data. Values come from the process list; shape grade is a visual estimate. ---------- */
const ZN={elec:{ko:'전극',c:'--z-elec'},asm:{ko:'조립',c:'--z-asm'},form:{ko:'화성',c:'--z-form'},post:{ko:'후공정',c:'--z-post'},ware:{ko:'창고',c:'--z-ware'}};
const PROC=[
{p:1,k:'믹싱',en:'Mixing',z:'elec',say:'커다란 반죽 기계입니다. 가루와 용매를 섞어 먹물 같은 슬러리를 만듭니다.',n:'극별 1대',t:'4시간/배치',tg:'추정',u:'슬러리 배치',tr:'batch_id',hold:'배치',mes:'배치 번호를 만들고 투입 자재 lot, 고형분, 점도를 묶어 둡니다.',shape:'추정'},
{p:2,k:'슬러리 탱크',en:'Tank transfer',z:'elec',say:'반죽을 다음 기계로 보내기 전에 잠시 맡아 두는 통입니다. 오래 두면 성질이 변합니다.',n:'극별 2대',t:'2~12시간',tg:'가정',u:'슬러리 배치',tr:'batch_id + 탱크',hold:'배치',mes:'이송 기록을 남기고, 12시간을 넘긴 배치는 코터에 못 들어가게 막습니다.',shape:'가정'},
{p:3,k:'코터+건조로',en:'Coating+Drying',z:'elec',say:'아주 긴 인쇄기입니다. 금속 호일에 검은 잉크를 얇게 바르고 80m 오븐을 지나며 말립니다.',n:'극별 1대',t:'60m/분, 50분/롤',tg:'추정',u:'모롤 3,000m',tr:'mother_roll_id',hold:'모롤',mes:'모롤 번호를 만들고 어느 슬러리 배치로 칠했는지 잇습니다. loading 요약도 받습니다.',shape:'확인'},
{p:4,k:'프레스',en:'Calendering',z:'elec',say:'국수 기계처럼 두 롤 사이로 눌러 두께를 고르게 맞춥니다.',n:'극별 1대',t:'80m/분, 37.5분/롤',tg:'추정',u:'모롤',tr:'mother_roll_id',hold:'모롤',mes:'같은 모롤에 공극률과 두께 요약을 붙입니다.',shape:'추정'},
{p:5,k:'슬리터',en:'Slitting',z:'elec',say:'넓은 롤을 칼날로 잘라 좁은 롤 4개로 나눕니다. 큰 키친타월을 네 토막 내는 일과 같습니다.',n:'극별 1대',t:'100m/분, 30분/롤, 4 lane',tg:'추정',u:'모롤→자롤 4개',tr:'slit_roll_id',hold:'자롤',mes:'모롤 하나를 자롤 4개로 나누고 lane 번호를 붙여 계보를 잇습니다.',shape:'추정'},
{p:6,k:'진공 건조',en:'Vacuum drying',z:'elec',say:'공기를 뺀 큰 건조기입니다. 롤 속에 남은 물기를 밤새 말립니다.',n:'2대, 극 공용',t:'16시간/배치',tg:'추정',u:'자롤 16개',tgu:'가정',tr:'slit_roll_id + dry_batch_id',hold:'자롤',mes:'자롤을 건조 배치로 묶고, 한 배치에 양극과 음극이 섞이지 않게 막습니다.',shape:'모름'},
{p:7,k:'노칭',en:'Notching',z:'elec',say:'쿠키 틀로 찍듯이 띠 가장자리를 찍어 전극마다 작은 귀(탭)를 만듭니다.',n:'극별 2대',t:'0.2초/장, 1.67시간/코일',tg:'추정',u:'코일 30,000장',tr:'notched_coil_id, tool_id',hold:'코일',mes:'코일 번호와 금형 번호를 함께 받습니다. 금형 번호가 없으면 거부합니다.',shape:'추정'},
{p:8,k:'스태킹',en:'Stacking',z:'asm',say:'샌드위치를 만들듯 양극, 분리막, 음극을 번갈아 쌓습니다. 트레이는 여기서 시작됩니다.',n:'4대',t:'40초/셀, 960초/트레이',tg:'추정',u:'스택 1개',tr:'stack_id, 트레이 위치',hold:'논리 스택, 물리 트레이',mes:'투입 코일을 먼저 선언받습니다. 그래서 Hold 코일을 시작 전에 막을 수 있습니다.',shape:'추정'},
{p:9,k:'Hi-pot',en:'Hi-pot',z:'asm',say:'높은 전압을 걸어 안쪽이 맞닿은 곳이 없는지 봅니다. 풍선에 물을 넣기 전 새는 곳을 찾는 일과 같습니다.',n:'2대',t:'8초/셀',tg:'가정',u:'스택',tr:'stack_id',hold:'논리 스택, 물리 트레이',mes:'셀별 판정을 트레이 묶음으로 받고 불합격 스택을 분리합니다.',shape:'가정'},
{p:10,k:'탭 용접',en:'Tab welding',z:'asm',say:'전극 귀를 한 다발로 모아 전기가 나가는 손잡이(탭)를 붙입니다.',n:'2대',t:'8초/셀',tg:'가정',u:'스택',tr:'stack_id',hold:'논리 스택, 물리 트레이',mes:'용접 저항을 받고 탭 lot을 스택에 잇습니다.',shape:'가정'},
{p:11,k:'포장, 3면 실링',en:'Packaging',z:'asm',say:'스택을 은박 봉투에 넣고 세 변을 열로 붙입니다. 여기서 셀 번호가 처음 생깁니다.',n:'2대',t:'15초/셀',tg:'가정',u:'셀',tr:'cell_id 발행',hold:'논리 셀, 물리 트레이',mes:'셀 번호를 발행하고 스택 번호를 이어받습니다. 파우치 lot도 잇습니다.',shape:'추정'},
{p:12,k:'주액, 임시 실링',en:'Filling',z:'asm',say:'봉투의 열린 쪽으로 전해액을 주사하고 임시로 막습니다.',n:'4대',t:'40초/셀',tg:'가정',u:'셀',tr:'cell_id',hold:'논리 셀, 물리 트레이',mes:'주입량을 셀별로 받고 전해액 lot을 셀에 잇습니다.',shape:'추정'},
{p:13,k:'Pre-aging',en:'Pre-aging',z:'form',say:'마른 스펀지가 물을 머금듯 전해액이 전극 속까지 스며들기를 기다립니다.',n:'랙 위치 510 [계산], 3D 슬롯 540',t:'36시간',tg:'특허·업계',u:'트레이',tr:'tray_id + cell_id',hold:'논리 셀, 물리 트레이',mes:'랙 위치를 기록하고 시간을 잽니다. 36시간 전에는 다음 공정을 거부하고 72시간을 넘기면 Hold합니다.',shape:'추정',aisle:0,rack:1},
{p:14,k:'Pre-charge',en:'Pre-charge',z:'form',say:'잠든 전지를 깨우는 첫 충전입니다. 아주 약한 전류로 천천히 넣습니다.',n:'충방전 랙 12 공유',t:'3시간',tg:'추정',u:'트레이',tr:'+ 채널(구함)',hold:'논리 셀, 물리 트레이',mes:'트레이가 앉은 랙 위치로 채널을 구합니다. 충전 용량을 셀별로 받습니다.',shape:'추정',aisle:0,rack:1},
{p:15,k:'Formation',en:'Formation',z:'form',say:'전지의 첫 훈련입니다. 평생 쓸 보호막이 전극 표면에 이때 만들어집니다.',n:'충방전 랙 12',t:'12시간',tg:'추정',u:'트레이',tr:'+ 채널(구함)',hold:'논리 셀, 물리 트레이',mes:'충전 용량과 전압 곡선 요약을 받습니다. 곡선 원본은 저장하지 않습니다.',shape:'추정',aisle:0,rack:1},
{p:16,k:'HT aging',en:'HT aging',z:'form',say:'따뜻한 방에 하루 재우며 보호막을 안정시킵니다.',n:'챔버 위치 340 [계산], 3D 슬롯 360',t:'24시간',tg:'추정',u:'트레이',tr:'tray_id + cell_id',hold:'논리 셀, 물리 트레이',mes:'온도 기록을 받습니다. 24시간 미만은 거부하고 72시간을 넘기면 Hold합니다.',shape:'추정',aisle:0,rack:1},
{p:17,k:'디개싱, 2차 실링',en:'Degassing',z:'post',say:'첫 충전 때 생긴 가스를 뺍니다. 부푼 주머니를 따고 다시 봉합니다.',n:'3대',t:'30초/셀',tg:'가정',u:'셀',tr:'cell_id',hold:'논리 셀, 물리 트레이',mes:'셀별 무게 변화를 받습니다.',shape:'모름'},
{p:18,k:'Capacity',en:'Capacity',z:'form',say:'전지 체력 측정입니다. 끝까지 비우고 채우며 실제로 얼마나 담기는지 잽니다.',n:'충방전 랙 12 공유',t:'6시간',tg:'가정',u:'트레이',tr:'+ 채널(구함)',hold:'논리 셀, 물리 트레이',mes:'방전 용량을 받습니다. 이 값이 등급의 입력이 됩니다.',shape:'추정',aisle:0,rack:1},
{p:19,k:'Shipping SoC',en:'Shipping SoC',z:'form',say:'안전하게 나르도록 30%만 채워 둡니다. 새 휴대폰이 반쯤 충전되어 오는 것과 같습니다.',n:'충방전 랙 12 공유',t:'1시간, SOC 30%',tg:'추정',u:'트레이',tr:'+ 채널(구함)',hold:'논리 셀, 물리 트레이',mes:'충전량을 받습니다. 그 뒤 4시간 정치가 지나야 OCV1을 받습니다.',shape:'추정',aisle:0,rack:1},
{p:20,k:'OCV1',en:'OCV1',z:'post',say:'첫 전압을 재서 적어 둡니다. 일주일 뒤와 비교할 출발 값입니다.',n:'검사기 2대 (OCV2와 공용)',t:'5초/셀, 앞에 정치 4시간',tg:'가정',u:'셀',tr:'cell_id',hold:'논리 셀, 물리 트레이',mes:'OCV1과 측정 온도를 받고, Track-out 시각으로 정치 시간을 계산합니다.',shape:'추정'},
{p:21,k:'RT aging',en:'RT aging',z:'form',say:'상온에 일주일 둡니다. 바람 새는 타이어를 찾듯 전압이 혼자 떨어지는 전지를 가려냅니다.',n:'랙 위치 2,380 [계산], 3D 슬롯 2,400',t:'168시간',tg:'추정',u:'트레이',tr:'tray_id + cell_id',hold:'논리 셀, 물리 트레이',mes:'168시간 전에는 거부하고 192시간을 넘기면 트레이를 Hold합니다.',shape:'추정',aisle:1,rack:1},
{p:22,k:'OCV2',en:'OCV2',z:'post',say:'다시 전압을 재서 일주일 사이 얼마나 떨어졌는지 봅니다.',n:'검사기 2대 (OCV1과 공용)',t:'5초/셀',tg:'가정',u:'셀',tr:'cell_id',hold:'논리 셀, 물리 트레이',mes:'OCV2, ACIR을 받아 k-value를 계산하고 판정합니다. 판정은 설비가 아니라 MES가 합니다.',shape:'추정'},
{p:23,k:'최종 검사, 포장',en:'Final',z:'post',say:'겉모습을 마지막으로 보고 등급을 매겨 상자에 담습니다.',n:'2대',t:'15초/셀',tg:'가정',u:'셀',tr:'cell_id',hold:'논리 셀, 물리 트레이',mes:'외관과 등급을 셀별로 받습니다.',shape:'모름'},
{p:24,k:'창고',en:'Warehouse',z:'ware',say:'출하를 기다리는 고층 창고입니다. 사람 대신 크레인이 넣고 뺍니다.',n:'위치 360, 크레인 대수는 M1에서 정함',t:'체류 24시간',tg:'가정',u:'트레이',tr:'tray_id + inventory_unit_id',hold:'논리 셀, 물리 트레이',mes:'WMS가 위치를 기록합니다. 출고할 때 출하 게이트를 다시 평가합니다.',shape:'추정',aisle:'w',rack:1},
{p:25,k:'출하',en:'Shipping',z:'ware',say:'트럭에 실어 내보냅니다. 나간 셀은 Hold할 수 없고 고객 통보 목록으로 다룹니다.',n:'설비 없음',t:'즉시',tg:null,u:'출하 묶음',tr:'shipment_id + cell_id',hold:'Hold 불가',mes:'출하 묶음과 셀을 기록합니다. 이후 문제가 나면 통보 대상을 이 기록에서 찾습니다.',shape:'가정'}
];
const GRADE_SHAPE={'확인':'확인','추정':'추정','가정':'가정','모름':'모름'};
const PBYID=n=>PROC[n-1];

/* Isolation scene, example data. Tray and coil scale are example values. */
const COILS=[
 {id:'COIL-C-000231',where:'RT aging 쪽',cells:750,dist:{21:27,wait:5}},
 {id:'COIL-C-000238',where:'화성 랙과 HT',cells:750,dist:{13:6,charge:14,16:11}},
 {id:'COIL-C-000219',where:'RT aging과 창고',cells:750,dist:{21:13,24:19}},
 {id:'COIL-C-000244',where:'Pre-aging 쪽',cells:750,dist:{13:31}}
];
const COIL_ALL={id:'금형 구간 전체',where:'코일 110개',cells:null,dist:{13:210,charge:190,16:210,wait:50,21:1100,24:170},shipped:33069,all:true};
const QLABEL={13:'P13 Pre-aging',charge:'P14~P19 충방전 랙',16:'P16 HT aging',wait:'정치 대기',21:'P21 RT aging',24:'P24 창고'};
