"use strict";
const $=id=>document.getElementById(id);
let token=null, actor=null, actorRoles=[], current="dashboard", revision=0, pending=false;
const names={dashboard:"运行概览",services:"服务管理",accounts:"用户管理",roles:"角色权限",media:"介质管理",audit:"审计记录",settings:"系统设置"};
const roleNames={Admin:"管理员",Applicant:"申请人",Approver:"审批人",Auditor:"审计员"};
const mediaNames={Available:"可用",Writing:"写入中",CheckedOut:"已借出",Cleaning:"清理中",Lost:"已挂失",NeedsReview:"待核对",Unknown:"未知"};
function el(tag,cls,text){const n=document.createElement(tag);if(cls)n.className=cls;if(text!==undefined)n.textContent=String(text);return n}
function add(parent,...children){parent.append(...children);return parent}
function btn(text,action,cls="secondary"){const b=el("button",cls,text);b.type="button";b.addEventListener("click",()=>guard(action,b));return b}
function pill(text,kind=""){return el("span","pill "+kind,text)}
function notice(message,error=false){const n=$("notice");n.hidden=false;n.className=error?"error":"";n.textContent=message}
async function guard(fn,b){if(b)b.disabled=true;try{await fn()}catch(e){notice(e.message,true)}finally{if(b)b.disabled=false}}
async function api(path,method="GET",body,download=false){
 const headers={};if(token)headers.Authorization="Bearer "+token;if(body!==undefined)headers["Content-Type"]=body instanceof Blob?"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet":"application/json";
 const r=await fetch(path,{method,headers,body:body===undefined?undefined:body instanceof Blob?body:JSON.stringify(body),cache:"no-store",credentials:"same-origin",redirect:"error"});
 if(r.status===401&&token){reset();throw Error("会话已失效，请重新登录。")}
 if(!r.ok){let message="请求失败（HTTP "+r.status+"）";try{const data=await r.json();if(typeof data==="string")message=data}catch{}if(r.status===401)message="账号或密码错误。";if(r.status===403)message="当前账号或设备没有执行此操作的权限。";if(r.status===429)message="操作过于频繁，请稍后重试。";throw Error(message)}
 return r.status===204?null:download?await r.blob():await r.json();
}
function reset(){sessionStorage.removeItem("fileexport.session");sessionStorage.removeItem("fileexport.page");token=null;actor=null;actorRoles=[];revision++;document.querySelectorAll("dialog[open]").forEach(d=>d.close());$("workspace").hidden=true;$("loginView").hidden=false;$("loginPassword").value="";checkSetup()}
async function checkSetup(){
 $("loginError").textContent="";$("retrySetup").hidden=true;$("loginForm").hidden=true;$("setupForm").hidden=true;
 try{const s=await api("/management/setup");
 $("clientDownloads").hidden=!s.downloads;
 if(s.initialized){$("loginTitle").textContent="管理员登录";$("loginDescription").textContent="使用拥有系统管理权限的账号登录。";$("loginForm").hidden=false}
 else{$("loginTitle").textContent="初始化管理中心";$("loginDescription").textContent=s.local?"首次使用，请为 admin 设置登录密码。":"请在业务服务器本机浏览器完成管理员初始化。";$("setupForm").hidden=!s.local}}
 catch(e){$("loginError").textContent=e.message;$("retrySetup").hidden=false}
}
$("retrySetup").addEventListener("click",checkSetup);
function authSubmit(id,fn){$(id).addEventListener("submit",async e=>{e.preventDefault();if(pending)return;pending=true;const b=e.target.querySelector("button");b.disabled=true;$("loginError").textContent="";try{await fn()}catch(err){$("loginError").textContent=err.message}finally{b.disabled=false;pending=false}})}
authSubmit("setupForm",async()=>{const password=$("setupPassword").value,confirmPassword=$("setupConfirm").value;
 if(password!==confirmPassword)throw Error("两次输入的密码不一致。");await api("/management/setup","POST",{password,confirmPassword});
 $("setupPassword").value="";$("setupConfirm").value="";await checkSetup();$("loginDescription").textContent="管理员已创建，请使用刚设置的密码登录。";$("loginPassword").focus()
});
authSubmit("loginForm",async()=>{const currentPassword=$("loginPassword").value;const s=await api("/session","POST",{login:$("loginName").value.trim(),password:currentPassword});$("loginPassword").value="";
 if(!s.roles.includes("Admin")){token=s.token;await api("/session","DELETE");token=null;throw Error("该账号没有系统管理权限。")}
 if(s.mustChangePassword){
  token=s.token;
  const next=prompt("当前密码为初始密码，请设置新密码。");
  const again=next===null?null:prompt("请再次输入新密码。");
  if(!next||next!==again){await api("/session","DELETE");token=null;throw Error("请先设置新密码后再登录。")}
  await api("/session/password","PUT",{currentPassword,newPassword:next});
 }
 sessionStorage.setItem("fileexport.session",JSON.stringify(s));
 await openWorkspace(s,"dashboard");
});
async function openWorkspace(s,page){
 token=s.token;actor=s.login;actorRoles=s.roles;document.querySelector('[data-page="audit"]').hidden=!actorRoles.includes("Auditor");$("actor").textContent=actor+" · "+actorRoles.map(role=>roleNames[role]||role).join(" / ");$("loginView").hidden=true;$("workspace").hidden=false;await navigate(page)
}
$("logout").addEventListener("click",async()=>{try{await api("/session","DELETE")}finally{reset()}});
$("refreshPage").addEventListener("click",()=>navigate(current));$("navigation").addEventListener("click",e=>{const b=e.target.closest("button[data-page]");if(b)navigate(b.dataset.page)});
function header(title,description){return add(el("div","page-heading"),add(el("div"),el("h2",null,title),el("p","muted",description)))}
function panel(title,...nodes){return add(el("section","panel"),el("h3",null,title),...nodes)}
function table(headers,rows){if(!rows.length)return el("div","empty","暂无记录");const t=el("table"),head=el("tr");headers.forEach(h=>head.append(el("th",null,h)));t.append(add(el("thead"),head));const body=el("tbody");rows.forEach(row=>{const tr=el("tr");row.forEach(value=>{const td=el("td");td.append(value instanceof Node?value:document.createTextNode(String(value??"—")));tr.append(td)});body.append(tr)});return add(el("div","table-scroll"),add(t,body))}
function time(s){return s?new Date(s).toLocaleString("zh-CN"):"尚无记录"}
function servicesCards(list){const grid=el("div","service-grid");list.forEach(s=>grid.append(add(el("section","service-card"),add(el("div","service-head"),el("h3",null,s.name),pill(s.state,s.state==="正常"||s.state==="在线"?"good":"warn")),el("p","muted",s.detail))));return grid}
async function dashboard(root){const [d,s,settings]=await Promise.all([api("/management/dashboard"),api("/management/services"),api("/management/settings")]);root.append(header("运行概览","查看当前业务、设备及服务运行情况。"),add(el("section","hero"),el("h2",null,settings.systemName),el("p",null,"文件外发审批、设备管控与审计统一管理。")));const grid=el("div","metrics");[["启用账号",d.users,"accounts"],["启用输出机",d.stations,"services"],["检测中",d.scanning],["待审批中检测不完整",d.incompleteReviews],["待审批申请",d.pending],["已完成外发",d.delivered],["已绑定介质",d.media,"media"]].forEach(([name,value,page])=>{const item=el(page?"button":"div","metric");if(page){item.type="button";item.onclick=()=>navigate(page)}grid.append(add(item,el("div","label",name),el("div","value",value)))});root.append(grid,panel("服务状态",servicesCards(s.services)),panel("输出机连接状态",stationTable(s.stations,false)))}
function stationTable(stations,actions){const rows=stations.map(s=>{const row=[s.number,pill(s.enabled?"已启用":"已停用",s.enabled?"good":""),pill(s.online&&s.enabled?"在线":"未确认在线",s.online&&s.enabled?"good":"warn"),time(s.lastSeen),s.asset||"未绑定",s.fileSystem||"—",mediaNames[s.mediaState]||"—"];if(actions)row.push(btn(s.enabled?"停用":"启用",async()=>{if(!confirm((s.enabled?"停用":"启用")+"该输出机？"))return;await api("/management/stations/"+s.id,"PUT",{enabled:!s.enabled});await navigate(current);notice("输出机设置已保存。")},s.enabled?"secondary danger":"secondary"));return row});return table(["输出机编号","管理状态","连接状态","最近心跳","绑定介质","文件系统","介质状态",...(actions?["操作"]:[])],rows)}
async function services(root){const s=await api("/management/services");root.append(header("服务管理","查看 API、数据库、检测服务及输出机的真实运行状态。"),servicesCards(s.services),panel("输出机",stationTable(s.stations,true),el("p","hint","停用输出机将禁止新的业务操作。存在未完成配置、借出或交付任务时不能停用。系统服务的启停由主机管理员操作。")))}
async function accounts(root){
 const list=await api("/accounts"), query=el("input"), state=el("select"), result=el("div"), count=el("span","muted");
 query.placeholder="搜索账号、姓名或角色";query.setAttribute("aria-label","搜索用户");
 ["全部状态","已启用","已停用"].forEach(v=>state.append(el("option",null,v)));
 function render(){const q=query.value.trim().toLowerCase();const rows=list.filter(u=>(state.selectedIndex===0||u.enabled===(state.selectedIndex===1))&&(!q||(u.login+" "+u.fullName+" "+u.roles.map(r=>roleNames[r]).join(" ")).toLowerCase().includes(q)));count.textContent="共 "+rows.length+" 个用户";result.replaceChildren(table(["账号","姓名","状态","角色","操作"],rows.map(u=>[u.login,u.fullName,pill(u.enabled?"启用":"停用",u.enabled?"good":""),u.roles.map(r=>roleNames[r]||r).join("、"),btn(u.login===actor?"编辑姓名":"编辑",()=>accountDialog(u))])))}
 query.oninput=render;state.onchange=render;render();root.append(header("用户管理","维护账号及角色。"),panel("账号列表",add(el("div","filters"),btn("新增用户",()=>accountDialog(null),"primary"),btn("Excel 导入",accountImportDialog),btn("下载模板",downloadAccountTemplate),query,state,count),result))
}
function field(label,input){const l=el("label",null,label);return add(el("div","field"),add(l,input))}
function accountDialog(user){const d=el("dialog"),form=el("form","dialog-form"),login=el("input"),fullName=el("input"),password=el("input"),enabled=el("input"),checks=el("div","checks");fullName.value=user?.fullName||"";fullName.maxLength=80;login.value=user?.login||"";login.readOnly=!!user;login.required=true;login.maxLength=120;password.type="password";password.autocomplete="new-password";password.maxLength=256;password.required=false;enabled.type="checkbox";enabled.checked=user?.enabled??true;const inputs=[];for(const [value,label] of Object.entries(roleNames)){const input=el("input");input.type="checkbox";input.value=value;input.checked=user?.roles.includes(value)??value==="Applicant";inputs.push(input);checks.append(add(el("label"),input,document.createTextNode(label)))}const err=el("p","error");const save=el("button","primary","保存");save.type="submit";form.append(el("h2",null,user?"编辑用户":"新增用户"),field("账号",login),field("姓名",fullName),field(user?"新密码（留空不修改）":"初始密码（留空为 123456）",password),add(el("label","checks"),enabled,document.createTextNode("启用账号")),el("h3",null,"角色权限"),checks,err,add(el("div","actions"),save,btn("取消",()=>d.close())));if(user?.login===actor){password.disabled=enabled.disabled=true;inputs.forEach(i=>i.disabled=true)}d.append(form);document.body.append(d);d.addEventListener("close",()=>d.remove());form.addEventListener("submit",async e=>{e.preventDefault();save.disabled=true;err.textContent="";try{if(!user&&login.value.trim()===actor)throw Error("不能覆盖当前账号。");if(!user&&(await api("/accounts")).some(u=>u.login.toLowerCase()===login.value.trim().toLowerCase()))throw Error("该账号已存在，请在列表中编辑。");if(!inputs.some(i=>i.checked))throw Error("请至少选择一个角色。");await api("/accounts","PUT",{login:login.value.trim(),fullName:fullName.value.trim(),password:password.value,enabled:enabled.checked,roles:inputs.filter(i=>i.checked).map(i=>i.value)});password.value="";d.close();await navigate(current);notice("用户设置已保存。")}catch(e){err.textContent=e.message}finally{save.disabled=false}});d.showModal()}
async function downloadAccountTemplate(){
 const blob=await api("/accounts/import-template","GET",undefined,true),url=URL.createObjectURL(blob);
 const a=el("a");a.href=url;a.download="FileExport-账号导入模板.xlsx";document.body.append(a);a.click();a.remove();setTimeout(()=>URL.revokeObjectURL(url),1000);
}
function accountImportDialog(){
 const d=el("dialog"),form=el("form","dialog-form"),file=el("input"),error=el("p","error"),save=el("button","primary","导入");
 file.type="file";file.accept=".xlsx";file.required=true;save.type="submit";
 form.append(el("h2",null,"Excel 批量导入账号"),el("p","hint","账号必填，角色、是否启用和密码可留空。已有账号不会被修改。"),btn("下载模板",downloadAccountTemplate),field("Excel 文件",file),error,add(el("div","actions"),save,btn("取消",()=>d.close())));
 d.append(form);document.body.append(d);d.onclose=()=>d.remove();
 form.onsubmit=async e=>{
  e.preventDefault();if(!file.files.length)return;
  save.disabled=true;error.textContent="";
  try{
   const result=await api("/accounts/import","POST",file.files[0]);
   await navigate("accounts");
   const summary="导入成功 "+result.imported+" 个，跳过 "+result.skipped+" 个，失败 "+result.failed+" 个。";
   notice(summary);
   form.replaceChildren(el("h2",null,"账号导入结果"),el("p",null,summary),table(["Excel 行号","账号","结果"],result.rows.map(r=>[r.row,r.login,r.message])),btn("关闭",()=>d.close(),"primary"));
  }catch(e){error.textContent=e.message}finally{save.disabled=false}
 };
 d.showModal();
}
async function roles(root){const list=await api("/management/roles");const grid=el("div","role-grid");list.forEach(r=>grid.append(add(el("div","role-card"),el("h3",null,r.name),el("p",null,r.description),el("small",null,r.id))));root.append(header("角色权限","系统内置四种角色，用户可同时拥有多个角色。"),grid)}
async function media(root){
 const [s,records]=await Promise.all([api("/management/services"),api("/media-management")]);
 const q=el("input"), result=el("div");q.placeholder="搜索介质编号或领取人";q.setAttribute("aria-label","搜索介质");
 function render(){const rows=records.filter(r=>!q.value.trim()||(r.assetTag+" "+(r.lastOperator||"")).toLowerCase().includes(q.value.trim().toLowerCase()));result.replaceChildren(table(["介质编号","状态","最近领取人","最近交付","处置原因","操作"],rows.map(r=>[r.assetTag,pill(r.releasedAt&&r.state==="NeedsReview"?"已隔离退役":mediaNames[r.state]||r.state,r.state==="Available"?"good":"warn"),r.lastOperator,r.deliveryState==="Delivered"?"已交付":r.deliveryState==="ReadyToEject"?"待弹出":r.deliveryState==="NeedsReview"?"待核对":r.deliveryState==="Writing"?"写入中":"—",r.reason,add(el("div","actions"),...(!r.releasedAt&&["Available","CheckedOut","NeedsReview"].includes(r.state)?[btn("挂失",()=>retireDialog(r,"ReportLost"),"secondary danger")]:[]),...(!r.releasedAt&&r.state==="NeedsReview"?[btn("恢复待核对",()=>restoreDialog(r),"secondary"),btn("隔离退役",()=>retireDialog(r,"Quarantine"),"secondary danger")]:[]))])))}
 q.oninput=render;render();root.append(header("介质管理","绑定及换盘在对应输出机操作。"),panel("已登记介质",add(el("div","filters"),q),result),panel("输出机绑定",stationTable(s.stations,false)))
}
function restoreDialog(row){
 const d=el("dialog"),form=el("form","dialog-form"),reason=el("textarea"),err=el("p","error"),save=el("button","primary","恢复待核对");
 reason.required=true;reason.maxLength=500;save.type="submit";const operationId=crypto.randomUUID();
 form.append(el("h2",null,"恢复待核对 · "+row.assetTag),el("p","hint","盘回到可用，尚未交付的待核对申请可以再次导出。盘内若已有残留文件，需解除绑定后重新格式化。"),field("恢复原因",reason),err,add(el("div","actions"),save,btn("取消",()=>d.close())));
 d.append(form);document.body.append(d);d.onclose=()=>d.remove();
 form.onsubmit=async e=>{e.preventDefault();if(!reason.value.trim()){err.textContent="请填写恢复原因。";return}save.disabled=true;try{await api("/media-management/"+row.stationId+"/"+row.bindingId+"/restore","POST",{operationId,action:"Restore",expectedState:"NeedsReview",reason:reason.value.trim()});d.close();await navigate("media");notice("介质已恢复，可再次导出。")}catch(e){err.textContent=e.message}finally{save.disabled=false}};d.showModal();
}
function retireDialog(row,action){
 const label=action==="ReportLost"?"挂失":"隔离退役",d=el("dialog"),form=el("form","dialog-form"),reason=el("textarea"),err=el("p","error"),save=el("button","primary",label);
 reason.required=true;reason.maxLength=500;save.type="submit";const operationId=crypto.randomUUID();
 form.append(el("h2",null,label+" · "+row.assetTag),el("p","hint","处置后解除绑定，该介质不能再次登记。"),field("处置原因",reason),err,add(el("div","actions"),save,btn("取消",()=>d.close())));
 d.append(form);document.body.append(d);d.onclose=()=>d.remove();
 form.onsubmit=async e=>{e.preventDefault();if(!reason.value.trim()){err.textContent="请填写处置原因。";return}save.disabled=true;try{await api("/media-management/"+row.stationId+"/"+row.bindingId+"/retire","POST",{operationId,action,expectedState:row.state,reason:reason.value.trim()});d.close();await navigate("media");notice("介质处置已完成。")}catch(e){err.textContent=e.message}finally{save.disabled=false}};d.showModal();
}
function auditSize(n){return n<1024?n+" B":n<1048576?(n/1024).toFixed(1)+" KB":n<1073741824?(n/1048576).toFixed(1)+" MB":(n/1073741824).toFixed(2)+" GB"}
function auditDetail(d,searchName=""){
 const holder=el("div","audit-detail"),nav=el("div","actions"),content=el("div");
 function showFiles(){
  const files=searchName?[...d.files].sort((a,b)=>Number(b.name.toLowerCase().includes(searchName.toLowerCase()))-Number(a.name.toLowerCase().includes(searchName.toLowerCase()))):d.files;
  let page=0;const rows=el("div"),info=el("span","hint"),prev=btn("上一页",()=>{page--;render()}),next=btn("下一页",()=>{page++;render()});
  function render(){info.textContent="共 "+d.files.length+" 个文件 · 第 "+(page+1)+" 页";prev.disabled=page===0;next.disabled=(page+1)*50>=d.files.length;
   rows.replaceChildren(table(["文件名","大小","检测结果","输出核验","检测明细"],files.slice(page*50,(page+1)*50).map(f=>{
    const evidence=el("details");evidence.append(el("summary",null,"查看"));
    let matches=[];try{matches=JSON.parse(f.findings||"[]")}catch{}
    const groups=new Map();for(const m of matches){const k=[m.marker,m.location,m.note].filter(Boolean).join(" · ");groups.set(k,(groups.get(k)||0)+1)}
    evidence.append(el("p","hint",[f.scanMessage,...Array.from(groups,([k,n])=>k+" · "+n+" 处")].filter(Boolean).join("\n")||"没有记录其他检测说明。"));
    return [searchName&&f.name.toLowerCase().includes(searchName.toLowerCase())?el("strong",null,f.name):f.name,auditSize(f.length),f.scanResult,f.verifiedAttempts.length?"第 "+f.verifiedAttempts.join("、")+" 次已核验":"未确认写入",evidence];
   })));
  }render();content.replaceChildren(add(el("div","actions"),prev,next,info),rows);
 }
 function showEvents(){content.replaceChildren(table(["时间","操作","人员","输出次数","介质编号","文件"],d.events.map(e=>[time(e.time),e.action,e.user,e.attempt?"第 "+e.attempt+" 次":"—",e.asset,e.file])))}
 function showInfo(){content.replaceChildren(table(["项目","内容"],[["申请编号",d.number],["申请人",d.requester],["审批人",d.reviewer],["接收方",d.recipient],["外发用途",d.purpose],["审批意见",d.decision||"尚无审批意见"],["签名",d.signer],["审批时间",d.decidedAt?time(d.decidedAt):"—"]]))}
 const tabs=[["文件明细",showFiles],["流程记录",showEvents],["申请详情",showInfo]];
 for(const [name,show] of tabs)nav.append(btn(name,()=>{for(const b of nav.children)b.className=b.textContent===name?"primary":"secondary";show()}));
 nav.firstChild.className="primary";showFiles();return add(holder,nav,content)
}
async function audit(root){
 const since=el("input"),until=el("input"),person=el("input"),asset=el("input"),file=el("input"),number=el("input"),state=el("select"),results=el("div"),count=el("span","hint");
 since.type=until.type="date";const filters=el("div","audit-filters");
 for(const [input,label] of [[since,"起始日期"],[until,"结束日期"],[person,"人员账号"],[asset,"介质编号"],[file,"文件名"],[number,"申请编号"],[state,"流程状态"]]){input.setAttribute("aria-label",label);filters.append(field(label,input))}
 for(const value of ["全部状态","进行中","已完成","已撤销","已驳回","异常","介质操作"])state.append(el("option",null,value));
 let page=1,opened=null,openButton=null;
 const prev=btn("上一页",async()=>{page--;await load()}),next=btn("下一页",async()=>{page++;await load()});
 async function load(){
  const params=new URLSearchParams({page:String(page),person:person.value.trim(),asset:asset.value.trim(),file:file.value.trim(),number:number.value.trim(),state:state.selectedIndex?state.value:""});
  if(since.value)params.set("since",new Date(since.value+"T00:00:00").toISOString());if(until.value){const d=new Date(until.value+"T00:00:00");d.setDate(d.getDate()+1);params.set("until",d.toISOString())}
  const result=await api("/audit/records?"+params);opened=openButton=null;prev.disabled=page===1;next.disabled=!result.hasMore;count.textContent="第 "+page+" 页 · "+result.records.length+" 条记录";
  const main=table(["申请时间","申请编号","申请人 / 操作人","文件数及大小","状态 / 当前阶段","介质编号","操作"],result.records.map(r=>{
   const button=btn("展开详情",async()=>{
    if(opened){opened.remove();if(openButton===button){opened=openButton=null;button.textContent="展开详情";return}openButton.textContent="展开详情";opened=openButton=null}
    const content=r.request?auditDetail(await api("/audit/records/"+r.request),file.value.trim()):el("p","hint",r.stage+" · "+r.person+" · "+(r.reason||"无其他处置说明"));
    const tr=el("tr","audit-expanded"),td=el("td");td.colSpan=7;td.append(content);tr.append(td);button.closest("tr").after(tr);opened=tr;openButton=button;button.textContent="收起详情";
   });
   return [time(r.time),r.request?r.number:"介质操作",r.person,r.request?r.fileCount+" 个 · "+auditSize(r.totalSize):"—",r.category==="介质操作"?r.stage:r.category+" · "+r.stage,r.asset,button]
  }));results.replaceChildren(main)
 }
 async function search(){page=1;await load()}
 root.append(header("审计记录","按申请查看完整外发流程，展开查看文件及操作明细。"),panel("筛选条件",filters,add(el("div","actions"),btn("查询",search,"primary"),btn("清除筛选",async()=>{since.value=until.value=person.value=asset.value=file.value=number.value="";state.selectedIndex=0;await search()}),prev,next,count)),panel("审计记录",results));await load();
}
async function settings(root){
 const s=await api("/management/settings");
 const name=el("input");name.value=s.systemName;name.maxLength=80;
 function number(value,min,max){const n=el("input");n.type="number";n.min=min;n.max=max;n.value=value??"";return n}
 const days=number(s.retentionDays,0,36500);days.placeholder="留空使用部署配置";
 const timeout=number(s.timeoutSeconds,5,1800),pages=number(s.maxPages,1,512),members=number(s.maxArchiveMembers,1,2000),mib=number(s.maxArchiveMiB,1,8192);
 const whole=number(s.fileTimeoutSeconds,60,7200),depth=number(s.maxArchiveDepth,1,8),confidence=number(s.ocrMinConfidence,55,95);
 const fs=el("select");for(const format of ["NTFS","exFAT","FAT32"]){const option=el("option",null,format);option.value=format;fs.append(option)}fs.value=s.defaultFileSystem;
 const keywords=el("textarea");keywords.rows=7;keywords.value=s.keywords.join("\n");keywords.placeholder="每行一个关键词";
 root.append(header("系统设置",""),
 panel("基本设置",field("系统名称",name),field("文件留存天数",days),el("p","hint","0 表示不启用新的到期清理，留空使用部署配置。")),
 panel("介质设置",field("新绑定 U 盘默认文件系统",fs)),
 panel("检测与预览设置",field("单次渲染或 OCR 超时（秒）",timeout),field("整个文件检测时限（秒）",whole),field("最大预览页数",pages),
 field("OCR 最低置信度",confidence),field("压缩包最大嵌套层数",depth),field("压缩包累计成员数量",members),field("压缩包累计解压量（MiB）",mib),field("敏感关键词（每行一个）",keywords),
 el("p","hint","检测超时、压缩包超限或文字识别置信度不足时，不允许直接批准外发。"),
 el("p","hint","规则版本 "+s.ruleVersion+"。设置用于后续检测，不修改既有审批结果。")),
 panel("预览组件",table(["组件","当前状态"],[["Office 转换",s.components.office?"已安装":"未配置"],["PDF 渲染",s.components.pdf?"已安装":"未配置"],["OCR 文字识别",s.components.ocr?"已安装":"未配置"],["HTML 排版渲染",s.components.browser?"已安装":"未配置"]])),
 add(el("div","actions"),btn("保存设置",async()=>{
  const value=days.value===""?null:Number(days.value);
  if(!name.value.trim()||value!==null&&(!Number.isInteger(value)||value<0||value>36500))throw Error("请填写有效的系统名称和留存天数。");
  for(const control of [timeout,whole,pages,members,mib,depth,confidence])if(control.value===""||!control.checkValidity()||!Number.isInteger(Number(control.value)))throw Error("请检查检测与预览设置。");
  if(value!==s.retentionDays&&value!==null&&value>0&&!confirm("启用留存清理后，符合条件的历史文件可能被删除。确认保存？"))return;
  await api("/management/settings","PUT",{systemName:name.value.trim(),retentionDays:value,defaultFileSystem:fs.value,
    timeoutSeconds:Number(timeout.value),fileTimeoutSeconds:Number(whole.value),maxPages:Number(pages.value),maxArchiveMembers:Number(members.value),maxArchiveMiB:Number(mib.value),
    maxArchiveDepth:Number(depth.value),ocrMinConfidence:Number(confidence.value),
    keywords:keywords.value.split(/\r?\n/).map(v=>v.trim()).filter(Boolean)});
  await navigate("settings");notice("设置已保存。")
 },"primary")));
}

const pages={dashboard,services,accounts,roles,media,audit,settings};
async function navigate(page){if(!token||!pages[page]||!actorRoles.includes("Admin"))return;if(page==="audit"&&!actorRoles.includes("Auditor"))page="dashboard";current=page;sessionStorage.setItem("fileexport.page",page);const epoch=++revision;$("crumb").textContent=names[page];$("notice").hidden=true;document.querySelectorAll("#navigation button").forEach(b=>b.classList.toggle("active",b.dataset.page===page));const dest=$("pageContent");dest.setAttribute("aria-busy","true");$("refreshPage").disabled=true;dest.replaceChildren(el("div","loading","正在读取"+names[page]+"…"));const next=el("div");try{await pages[page](next);if(epoch===revision)dest.replaceChildren(next)}catch(e){if(epoch===revision){dest.replaceChildren(header(names[page],"无法读取此页面。"),btn("重试",()=>navigate(page)));notice(e.message,true)}}finally{if(epoch===revision){dest.setAttribute("aria-busy","false");$("refreshPage").disabled=false}}}
const saved = JSON.parse(sessionStorage.getItem("fileexport.session") || "null");
const lastPage = sessionStorage.getItem("fileexport.page");
if (saved?.token && Date.parse(saved.expiresAt) > Date.now()) {
    openWorkspace(saved, Object.hasOwn(pages,lastPage) ? lastPage : "dashboard");
} else reset();
