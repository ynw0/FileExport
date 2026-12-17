const { chromium } = require("playwright");
const http=require("http"),fs=require("fs"),path=require("path");
const out="ui-previews";fs.mkdirSync(out,{recursive:true});
const www=path.resolve("src/Server/wwwroot");
const id="00000000-0000-0000-0000-000000000001";
const date="2026-12-11T01:30:00Z";
const sample={
 "/management/setup":{initialized:true,local:true},
 "/session":{token:"preview-only",login:"admin",roles:["Admin","Auditor"]},
 "/management/dashboard":{users:8,stations:2,pending:3,delivered:27,media:2,scanning:1,incompleteReviews:1},
 "/management/settings":{systemName:"文件外发管控",retentionDays:90,defaultFileSystem:"NTFS",ruleVersion:1,keywords:[],components:{office:true,pdf:true,ocr:true,browser:true}},
 "/management/services":{services:[{name:"业务 API",state:"正常",detail:"当前请求响应正常"},{name:"PostgreSQL",state:"正常",detail:"数据库查询成功"},{name:"文件检测服务",state:"在线",detail:"2026-12-11 09:30:00"}],stations:[{id,enabled:true,online:true,lastSeen:date,asset:"USB-001",fileSystem:"NTFS",mediaState:"Available"},{id:"00000000-0000-0000-0000-000000000002",enabled:true,online:false,lastSeen:date,asset:"USB-002",fileSystem:"exFAT",mediaState:"CheckedOut"}]},
 "/accounts":[{login:"admin",enabled:true,roles:["Admin","Auditor"]},{login:"applicant",enabled:true,roles:["Applicant"]},{login:"reviewer",enabled:true,roles:["Approver"]},{login:"test-user",enabled:false,roles:["Applicant"]}],
 "/management/roles":[{id:"Admin",name:"管理员",description:"用户、角色、系统设置与介质管理"},{id:"Applicant",name:"申请人",description:"提交外发申请、查询本人任务、领取批准文件"},{id:"Approver",name:"审批人",description:"审核分配的申请及文件预览"},{id:"Auditor",name:"审计员",description:"查看业务及外发审计记录"}],
 "/media-management":[{stationId:id,bindingId:id,assetTag:"USB-001",state:"Available",lastOperator:"applicant",deliveryState:"Delivered"},{stationId:id,bindingId:id,assetTag:"USB-002",state:"NeedsReview",lastOperator:"applicant",deliveryState:"NeedsReview"}],
 "/audit/records":{records:[{request:id,number:"20261211-applicant-0001",time:date,person:"applicant",fileCount:2,totalSize:3390000,category:"已完成",stage:"已安全弹出，待归还",asset:"USB-001"},{request:null,time:date,person:"admin",category:"介质操作",stage:"绑定专用盘",asset:"USB-001"}],hasMore:false},
 ["/audit/records/"+id]:{number:"20261211-applicant-0001",requester:"applicant",reviewer:"reviewer",recipient:"合作单位",purpose:"联调",decision:"同意外发",files:[{name:"设备检测报告.html",length:3380000,scanResult:"未发现关键词",scanMessage:"",findings:"[]",verifiedAttempts:[1]},{name:"技术资料.zip",length:10000,scanResult:"检测不完整",scanMessage:"部分成员无法检测",findings:"[]",verifiedAttempts:[1]}],events:[{time:date,action:"审批通过",user:"reviewer",asset:"",attempt:0,file:""},{time:date,action:"确认安全弹出",user:"applicant",asset:"USB-001",attempt:1,file:""}]}
};
const server=http.createServer((req,res)=>{
 const url=new URL(req.url,"http://localhost").pathname;
 if(Object.hasOwn(sample,url)){res.setHeader("Content-Type","application/json; charset=utf-8");res.end(JSON.stringify(sample[url]));return;}
 const name=url==="/"?"index.html":url.slice(1);if(!["index.html","admin.js","admin.css"].includes(name)){res.statusCode=404;res.end();return;}
 res.setHeader("Content-Type",name.endsWith(".js")?"application/javascript":name.endsWith(".css")?"text/css":"text/html; charset=utf-8");res.end(fs.readFileSync(path.join(www,name)));
});
(async()=>{
 await new Promise(r=>server.listen(0,"127.0.0.1",r));
 const b=await chromium.launch({headless:true,channel:"msedge"});
 try{
 const p=await b.newPage({viewport:{width:1440,height:960},deviceScaleFactor:1,reducedMotion:"reduce"});
 p.on("pageerror",e=>console.error(e));
 const save=async n=>{await p.screenshot({path:out+"/web-"+n+".png",fullPage:true});};
 await p.goto("http://127.0.0.1:"+server.address().port);
 await p.locator("#loginForm").waitFor({state:"visible"});await save("login");
 sample["/management/setup"]={initialized:false,local:true};await p.reload();await p.locator("#setupForm").waitFor({state:"visible"});await save("setup");
 sample["/management/setup"]={initialized:true,local:true};await p.reload();await p.locator("#loginPassword").fill("preview");await p.locator("#loginForm button").click();
 for(const name of ["dashboard","services","accounts","roles","media","audit","settings"]){
 await p.locator('[data-page="'+name+'"]').click();
 await p.waitForFunction(()=>document.querySelector("#pageContent").getAttribute("aria-busy")==="false");
 if(await p.locator("#notice.error").isVisible())throw Error(await p.locator("#notice").innerText());
 await save(name);
 if(name==="audit"){await p.getByRole("button",{name:"展开详情",exact:true}).first().click();await p.getByText("技术资料.zip",{exact:true}).waitFor();await save("audit-expanded");await p.getByRole("button",{name:"流程记录",exact:true}).click();await p.getByText("确认安全弹出",{exact:true}).waitFor();await p.getByRole("button",{name:"收起详情",exact:true}).click();}
 if(name==="accounts"){await p.getByRole("button",{name:"新增用户",exact:true}).click();await p.locator("dialog[open]").waitFor();await save("new-user");await p.getByRole("button",{name:"取消",exact:true}).click();}
 }
 } finally{await b.close();server.close();}
})().catch(e=>{console.error(e);process.exit(1)});
