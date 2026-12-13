'use strict';
const byId=id=>document.getElementById(id);
const panel=byId('panel'), dialog=byId('dialog');
const sections=['Overview','Goal','Findings','Roles','Changes','Tests','Interventions','Diagnostics'];
let selected, tab='Overview', snapshot, previous, file, busy=false;
function el(tag, text, cls){
  const node=document.createElement(tag);
  if(text!=null) node.textContent=text;
  if(cls) node.className=cls;
  return node;
}
function action(text, fn){
  const button=el('button',text);
  button.onclick=fn;
  return button;
}
function label(run){return run.repo.split(/[\\/]/).pop() || run.repo}
function badge(run){
  let live=run.processAlive && run.status==='running';
  let text=live ? 'Running' : run.status==='running' ? 'Activity unconfirmed' :
    run.status==='paused' && run.processAlive ? 'Stopping' : run.status.replaceAll('_',' ');
  return el('span',text,live?'tag':'tag wait');
}
async function request(path,data){
  const headers={'X-ReviewLoop':sessionStorage.getItem('key')||''};
  const options={headers,cache:'no-store'};
  if(data){
    headers['Content-Type']='application/json';
    options.method='POST';options.body=JSON.stringify(data);
  }
  const response=await fetch('/api/'+path,options);
  if(response.status===403) throw Error('Session unavailable. Start a new dashboard with reviewloop ui.');
  if(response.status===202) return {};
  const result=await response.json();
  if(!response.ok) throw Error(result.error||'Run unavailable');
  return result;
}
function box(title,body){
  const row=el('div',null,'box');
  row.append(el('h3',title),el('p',body||'No detail recorded.'));
  panel.append(row);
}
function details(title,value,open=false){
  if(value==null) return;
  const item=el('details');
  item.open=open;
  item.append(el('summary',title),el('pre',typeof value==='string'?value:JSON.stringify(value,null,2)));
  panel.append(item);
}
const isOpen=f=>['pending','open','fixing'].includes(f.Status);
async function showFile(name,offset=0){
  const run=selected, current=tab, index=snapshot.files.indexOf(name);
  file=name;
  try{
    const page=await request('run/'+run+'/files/'+index+'?offset='+offset);
    if(run!==selected||tab!==current||file!==name) return;
    if(snapshot.files[index]!==name) return showFile(name);
    let output=byId('log');
    if(!output){ output=el('section');output.id='log';panel.append(output) }
    if(!offset) output.replaceChildren(el('pre',''));
    output.firstChild.textContent+=page.text||'(empty)';
    output.querySelector('button')?.remove();
    if(page.next>=0) output.append(action('Load more',()=>showFile(name,page.next)));
  }catch(e){byId('notice').textContent=e.message}
}
function files(pattern){
  const list=snapshot.files.filter(f=>pattern.test(f));
  if(!list.length){panel.append(el('p','No matching files yet.'));return}
  const choice=el('select');choice.setAttribute('aria-label','View evidence');
  for(const name of list) choice.add(new Option(name,name));
  if(list.includes(file)) choice.value=file;
  choice.onchange=()=>showFile(choice.value);
  panel.append(choice,action('Refresh evidence',()=>showFile(choice.value)));
  showFile(choice.value);
}
function render(){
  const {run,state:s}=snapshot, findings=s.Findings||[], roles=s.RoleCalls||[];
  const active=s.ActiveCriticCall||s.ActiveRoleCall;
  const title=run.stage.replaceAll('_',' ');
  byId('state').replaceChildren(badge(run));
  byId('title').textContent=label(run);
  byId('branch').textContent=(run.branch||'Detached HEAD')+'  ·  '+run.repo;
  byId('metrics').replaceChildren(...[
    ['Review round',run.cycle],['Open findings',findings.filter(isOpen).length],
    ['Commits',s.LoopCommits?.length||0],['Clean passes',run.clean]
  ].map(([k,v])=>{const cell=el('div');cell.append(el('small',k),el('strong',v));return cell}));
  byId('resume').hidden=run.processAlive||!['paused','limit_reached'].includes(run.status);
  byId('control').disabled=!run.processAlive && run.status!=='paused';
  for(const button of byId('tabs').children) button.setAttribute('aria-pressed',button.textContent===tab);
  const expanded=new Set([...panel.querySelectorAll('details[open] summary')].map(n=>n.textContent));
  const old=panel.querySelector('pre');
  const scroll=old?.scrollTop||0;
  panel.replaceChildren();
  switch(tab){
    case 'Overview':
      box(active?.Role||title,run.status==='paused' ? 'Paused at '+s.Operator.Pause.At+' · '+(s.Operator.Requests||[]).filter(r=>s.Operator.Pause.RequestIds.includes(r.Id)).map(r=>r.Message).join(' · ')
        : 'Stage: '+title+' · Last checkpoint '+new Date(run.updated).toLocaleString());
      if(s.BlockedReason) box('Attention',s.BlockedReason);
      if(s.TaskContext) box('Assignment',s.TaskContext);
      panel.append(el('h2','Open findings'));
      if(!findings.some(isOpen)) panel.append(el('p','No open findings recorded.'));
      for(const f of findings.filter(isOpen)) box(f.Title,f.Description);
      panel.append(el('h2','Recent decisions'));
      if(!roles.length) panel.append(el('p','Waiting for the first role result.'));
      for(const role of roles.slice(-5).reverse()) box(role.Role+' · '+role.CallId,
        role.StructuredResult?.summary||role.FailureReason||role.FinalMessage||(role.Success?'Completed':'Failed'));
      break;
    case 'Goal':
      box('Original assignment',s.TaskContext||'Reconstructed by the Architect.');
      details('Shared goal',s.ArchitectWork?.Goal,true);
      for(const order of s.ArchitectWork?.Orders||[]) details(order.status+' · '+order.objective,order);
      details('Overall assessment',s.ArchitectWork?.OverallAssessment);
      break;
    case 'Findings':
      if(!findings.length) panel.append(el('p','No findings recorded.'));
      for(const f of findings) details(f.Status+' · '+f.Title,f);
      details('Latest review',s.LastReview);details('Last repair',s.LastFixerResult);break;
    case 'Roles':
      if(active) details('Active · '+active.Role,active);
      for(const role of roles.slice().reverse()) details(role.CallId+' · '+role.Role,role);
      files(/\.instructions\.txt$/);break;
    case 'Changes': {
      details('Commits',s.LoopCommits,true);details('Prepared commit',s.PendingCommit);
      const text=el('pre','Loading tracked changes…');panel.append(el('h3','Tracked changes from '+s.ReviewBase),text);
      async function load(offset){
        try {
          const value=await request('run/'+run.id+'/diff?offset='+offset);
          if(!text.isConnected) return;
          if(!offset) text.textContent='';
          text.textContent+=value.text||'No tracked changes.';
          if(value.next>=0) {
            const more=action('Load more',()=>{more.remove();load(value.next)});
            panel.append(more);
          }
        } catch(e){text.textContent=e.message}
      }
      load(0);
      break;
    }
    case 'Tests':
      details('Targeted test',s.Operator?.TargetedTest?.Execution||s.LastFixerResult?.StructuredResult?.testExecution,true);
      details('Gate recovery',s.ActiveHostGateRecovery);
      files(/-gate-/);break;
    case 'Interventions':
      for(const r of snapshot.pending||[]) if(r.Source==='mailbox') details(r.Status+' · '+(r.Kind||'request')+' · '+(r.Message||r.Reason),r);
      if(!s.Operator?.Requests?.length&&!snapshot.pending?.length) panel.append(el('p','No requests yet.'));
      for(const r of (s.Operator?.Requests||[]).slice().reverse()) details(r.Kind+' · '+(r.Status||r.Deliveries?.map(d=>d.Status).join(', '))+' · '+r.Message,r);
      details('Pause',s.Operator?.Pause);break;
    case 'Diagnostics':
      details('Process and checkpoint',run,true);
      details('Execution', {models:s.ModelSettings,base:s.ReviewBaseCommit,head:s.CurrentHead,lessons:s.LessonsLearned});
      files(/./);break;
  }
  for(const item of panel.querySelectorAll('details')) if(expanded.has(item.firstChild.textContent)) item.open=true;
  const pre=panel.querySelector('pre');if(pre) pre.scrollTop=scroll;
}
for(const name of sections) byId('tabs').append(action(name,()=>{tab=name;file=null;render()}));
function select(id){
  selected=id;previous=null;file=null;tab='Overview';snapshot=null;
  byId('notice').textContent='';byId('detail').hidden=true;refresh();
}
async function refresh(){
  if(busy) return;
  busy=true;
  try{
    const list=await request('runs');
    byId('count').textContent=list.length;
    if(!list.some(r=>r.id===selected) && !dialog.open){
      selected=list[0]?.id;previous=null;tab='Overview';
    }
    const id=selected;
    byId('runs').replaceChildren(...list.map(run=>{
      const button=action('',()=>select(run.id));
      button.setAttribute('aria-current',run.id===id);
      button.append(el('strong',label(run)),el('small',run.branch+' · '+run.id.slice(0,7)),badge(run));
      return button;
    }));
    byId('empty').hidden=!!id;
    if(id){
      const detail=await request('run/'+id);
      if(tab==='Interventions') detail.pending=await request('run/'+id+'/pending');
      if(selected!==id) return;
      const key=[id,detail.run.updated,detail.run.processAlive,detail.files.join(),JSON.stringify(detail.pending)].join('|');
      snapshot=detail;
      if(previous!==key){render();previous=key}
    }
    byId('detail').hidden=!id;
    byId('connection').textContent='●  Local · '+new Date().toLocaleTimeString();
  }catch(e){byId('connection').textContent=e.message}
  finally{busy=false}
}
byId('control').onclick=()=>{
  byId('destination').textContent=snapshot.run.repo+' · '+selected;
  dialog.dataset.run=selected; dialog.showModal();
};
document.querySelector('.close').onclick=()=>dialog.close();
byId('action').onchange=()=>{
  const mode=byId('action').value;
  byId('recipients').hidden=mode!=='message';byId('boundary').hidden=mode!=='pause';
  byId('hint').textContent=({pause:'A safe halt may take time. Your explicit release will be required.',
    critic:'One critique at the next eligible round boundary.',reassess:'The Architect must evaluate the evidence before further fixing, commit or completion.',
    message:'Messages normally wait for the next matching role call.'})[mode];
};
byId('action').onchange();
byId('command').onsubmit=async e=>{
  e.preventDefault();
  const mode=byId('action').value, id=dialog.dataset.run;
  const target=mode==='message'?new FormData(e.target).getAll('role').join(','):mode==='pause'?byId('at').value:null;
  if(mode==='message'&&!target){byId('error').textContent='Choose at least one recipient.';return}
  const body={action:mode,message:byId('message').value,target,required:mode==='message'&&byId('required').checked};
  if(e.target.dataset.pending!==JSON.stringify(body)){
    e.target.dataset.pending=JSON.stringify(body); e.target.dataset.id=crypto.randomUUID();
  }
  byId('send').disabled=true;
  try{
    const result=await request('run/'+id+'/actions',{...body,requestId:e.target.dataset.id});
    byId('notice').textContent='Request published · '+result.requestId+' · Check Interventions for the outcome.';
    e.target.reset();delete e.target.dataset.pending;byId('action').onchange();
    byId('error').textContent=''; dialog.close();refresh();
  }catch(err){byId('error').textContent=err.message}
  finally{byId('send').disabled=false}
};
byId('resume').onclick=async()=>{
  const run=snapshot.run;
  if(!confirm('Resume '+run.repo+' after addressing the reason for the stop?'))return;
  try{
    await request('run/'+run.id+'/actions',{action:'resume',target:run.pauseId,message:''});
    byId('notice').textContent='Resume requested. Checking the worker…';
  }catch(e){byId('notice').textContent=e.message}
};
refresh();setInterval(refresh,2200);
