"use strict";
const $=id=>document.getElementById(id);
let token=null, actor=null, current="dashboard", revision=0, pending=false;
const names={dashboard:"运行概览",services:"服务管理",accounts:"用户管理",roles:"角色权限",media:"介质管理",settings:"系统设置"};
const roleNames={Admin:"管理员",Applicant:"申请人",Approver:"审批人",Auditor:"审计员"};
const mediaNames={Available:"可用",Writing:"写入中",CheckedOut:"已借出",Cleaning:"清理中",Lost:"已挂失",NeedsReview:"待核对",Unknown:"未知"};
function el(tag,cls,text){const n=document.createElement(tag);if(cls)n.className=cls;if(text!==undefined)n.textContent=String(text);return n}
function add(parent,...children){parent.append(...children);return parent}
function btn(text,action,cls="secondary"){const b=el("button",cls,text);b.type="button";b.addEventListener("click",()=>guard(action,b));return b}
function pill(text,kind=""){return el("span","pill "+kind,text)}
function notice(message,error=false){const n=$("notice");n.hidden=false;n.className=error?"error":"";n.textContent=message}
async function guard(fn,b){if(b)b.disabled=true;try{await fn()}catch(e){notice(e.message,true)}finally{if(b)b.disabled=false}}
async function api(path,method="GET",body){
 const headers={};if(token)headers.Authorization="Bearer "+token;if(body!==undefined)headers["Content-Type"]="application/json";
 const r=await fetch(path,{method,headers,body:body===undefined?undefined:JSON.stringify(body),cache:"no-store",credentials:"same-origin",redirect:"error"});
 if(r.status===401&&token){reset();throw Error("会话已失效，请重新登录。")}
 if(!r.ok){let message="请求失败（HTTP "+r.status+"）";try{const data=await r.json();if(typeof data==="string")message=data}catch{}if(r.status===401)message="账号或密码错误。";if(r.status===403)message="当前账号或设备没有执行此操作的权限。";if(r.status===429)message="操作过于频繁，请稍后重试。";throw Error(message)}
 return r.status===204?null:await r.json();
}
function reset(){token=null;actor=null;revision++;$("workspace").hidden=true;$("loginView").hidden=false;$("loginPassword").value="";checkSetup()}
async function checkSetup(){
 $("loginError").textContent="";$("retrySetup").hidden=true;$("loginForm").hidden=true;$("setupForm").hidden=true;
 try{const s=await api("/management/setup");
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
authSubmit("loginForm",async()=>{const s=await api("/session","POST",{login:$("loginName").value.trim(),password:$("loginPassword").value});$("loginPassword").value="";
 if(!s.roles.includes("Admin")){token=s.token;await api("/session","DELETE");token=null;throw Error("该账号没有系统管理权限。")}
 token=s.token;actor=s.login;$("actor").textContent=actor;$("loginView").hidden=true;$("workspace").hidden=false;await navigate("dashboard")
});
$("logout").addEventListener("click",async()=>{try{await api("/session","DELETE")}finally{reset()}});
$("refreshPage").addEventListener("click",()=>navigate(current));$("navigation").addEventListener("click",e=>{const b=e.target.closest("button[data-page]");if(b)navigate(b.dataset.page)});
function header(title,description){return add(el("div","page-heading"),add(el("div"),el("h2",null,title),el("p","muted",description)))}
function panel(title,...nodes){return add(el("section","panel"),el("h3",null,title),...nodes)}
function table(headers,rows){if(!rows.length)return el("div","empty","暂无记录");const t=el("table"),head=el("tr");headers.forEach(h=>head.append(el("th",null,h)));t.append(add(el("thead"),head));const body=el("tbody");rows.forEach(row=>{const tr=el("tr");row.forEach(value=>{const td=el("td");td.append(value instanceof Node?value:document.createTextNode(String(value??"—")));tr.append(td)});body.append(tr)});return add(el("div","table-scroll"),add(t,body))}
function time(s){return s?new Date(s).toLocaleString("zh-CN"):"尚无记录"}
function servicesCards(list){const grid=el("div","service-grid");list.forEach(s=>grid.append(add(el("section","service-card"),add(el("div","service-head"),el("h3",null,s.name),pill(s.state,s.state==="正常"||s.state==="在线"?"good":"warn")),el("p","muted",s.detail))));return grid}
async function dashboard(root){const [d,s,settings]=await Promise.all([api("/management/dashboard"),api("/management/services"),api("/management/settings")]);root.append(header("运行概览","查看当前业务、设备及服务运行情况。"),add(el("section","hero"),el("h2",null,settings.systemName),el("p",null,"文件外发审批、设备管控与审计统一管理。")));const grid=el("div","metrics");[["启用账号",d.users],["启用输出机",d.stations],["待审批申请",d.pending],["已完成外发",d.delivered],["已绑定介质",d.media]].forEach(([name,value])=>grid.append(add(el("div","metric"),el("div","label",name),el("div","value",value))));root.append(grid,panel("服务状态",servicesCards(s.services)),panel("输出机连接状态",stationTable(s.stations,false)))}
function stationTable(stations,actions){const rows=stations.map(s=>{const row=[s.id,pill(s.enabled?"已启用":"已停用",s.enabled?"good":""),pill(s.online&&s.enabled?"在线":"未确认在线",s.online&&s.enabled?"good":"warn"),time(s.lastSeen),s.asset||"未绑定",s.fileSystem||"—",mediaNames[s.mediaState]||"—"];if(actions)row.push(btn(s.enabled?"停用":"启用",async()=>{if(!confirm((s.enabled?"停用":"启用")+"该输出机？"))return;await api("/management/stations/"+s.id,"PUT",{enabled:!s.enabled});await navigate(current);notice("输出机设置已保存。")},s.enabled?"secondary danger":"secondary"));return row});return table(["输出机编号","管理状态","连接状态","最近心跳","绑定介质","文件系统","介质状态",...(actions?["操作"]:[])],rows)}
async function services(root){const s=await api("/management/services");root.append(header("服务管理","查看 API、数据库、检测服务及输出机的真实运行状态。"),servicesCards(s.services),panel("输出机",stationTable(s.stations,true),el("p","hint","停用输出机将禁止新的业务操作。存在未完成配置、借出或交付任务时不能停用。系统服务的启停由主机管理员操作。")))}
async function accounts(root){const list=await api("/accounts");root.append(header("用户管理","新增账号、调整角色权限或停用账号。"),panel("账号列表",add(el("div","actions"),btn("新增用户",()=>accountDialog(null),"primary")),table(["账号","状态","角色","操作"],list.map(u=>[u.login,pill(u.enabled?"启用":"停用",u.enabled?"good":""),u.roles.map(r=>roleNames[r]||r).join("、"),u.login===actor?el("span","muted","当前账号"):btn("编辑",()=>accountDialog(u))]))))}
function field(label,input){const l=el("label",null,label);return add(el("div","field"),l,input)}
function accountDialog(user){const d=el("dialog"),form=el("form","dialog-form"),login=el("input"),password=el("input"),enabled=el("input"),checks=el("div","checks");login.value=user?.login||"";login.readOnly=!!user;login.required=true;login.maxLength=120;password.type="password";password.autocomplete="new-password";password.minLength=12;password.maxLength=256;password.required=!user;enabled.type="checkbox";enabled.checked=user?.enabled??true;const inputs=[];for(const [value,label] of Object.entries(roleNames)){const input=el("input");input.type="checkbox";input.value=value;input.checked=user?.roles.includes(value)??value==="Applicant";inputs.push(input);checks.append(add(el("label"),input,document.createTextNode(label)))}const err=el("p","error");const save=el("button","primary","保存");save.type="submit";form.append(el("h2",null,user?"编辑用户":"新增用户"),field("账号",login),field(user?"新密码（留空不修改）":"初始密码（至少 12 个字符）",password),add(el("label","checks"),enabled,document.createTextNode("启用账号")),el("h3",null,"角色权限"),checks,err,add(el("div","actions"),save,btn("取消",()=>d.close())));d.append(form);document.body.append(d);d.addEventListener("close",()=>d.remove());form.addEventListener("submit",async e=>{e.preventDefault();save.disabled=true;err.textContent="";try{await api("/accounts","PUT",{login:login.value.trim(),password:password.value,enabled:enabled.checked,roles:inputs.filter(i=>i.checked).map(i=>i.value)});password.value="";d.close();await navigate(current);notice("用户设置已保存。")}catch(e){err.textContent=e.message}finally{save.disabled=false}});d.showModal()}
async function roles(root){const list=await api("/management/roles");const grid=el("div","role-grid");list.forEach(r=>grid.append(add(el("div","role-card"),el("h3",null,r.name),el("p",null,r.description),el("small",null,r.id))));root.append(header("角色权限","系统内置四种角色，用户可同时拥有多个角色。"),grid)}
async function media(root){const s=await api("/management/services");root.append(header("介质管理","查看输出机当前绑定的介质及其使用状态。"),panel("当前绑定",stationTable(s.stations,false)),el("p","hint","绑定和换盘必须在对应输出端完成，以便核对实体 U 盘及驱动权限。挂失和隔离处置沿用办公端管理员的介质处置流程。"))}
async function settings(root){const s=await api("/management/settings");const name=el("input");name.value=s.systemName;name.maxLength=80;const days=el("input");days.type="number";days.min=0;days.max=36500;days.placeholder="留空使用部署配置";days.value=s.retentionDays??"";root.append(header("系统设置","维护系统名称、文件留存策略与介质配置。"),panel("基本设置",field("系统名称",name),field("文件留存天数",days),el("p","hint","0 表示不启动新的到期清理；留空使用检测服务部署配置。已开始的清理将继续完成。"),add(el("div","actions"),btn("保存设置",async()=>{const value=days.value===""?null:Number(days.value);if(!name.value.trim()||value!==null&&(!Number.isInteger(value)||value<0||value>36500))throw Error("请填写有效的系统名称和留存天数。");if(value!==null&&value>0&&!confirm("启用留存清理后，符合条件的历史文件可能被删除。确认保存？"))return;await api("/management/settings","PUT",{systemName:name.value.trim(),retentionDays:value});notice("设置已保存。")},"primary"))),panel("介质与检测",table(["项目","当前配置"],[["默认文件系统",s.defaultFileSystem],["检测规则版本",s.ruleVersion],["设备访问", "WinUSB 私有接口"]])));}
const pages={dashboard,services,accounts,roles,media,settings};
async function navigate(page){if(!token||!pages[page])return;current=page;const epoch=++revision;$("crumb").textContent=names[page];$("notice").hidden=true;document.querySelectorAll("#navigation button").forEach(b=>b.classList.toggle("active",b.dataset.page===page));const dest=$("pageContent");dest.replaceChildren(el("div","loading"));const next=el("div");try{await pages[page](next);if(epoch===revision)dest.replaceChildren(next)}catch(e){if(epoch===revision){dest.replaceChildren(header(names[page],"无法读取此页面。"),btn("重试",()=>navigate(page)));notice(e.message,true)}}}
checkSetup();