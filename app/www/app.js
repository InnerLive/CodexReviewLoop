'use strict';
const dialog=byId('dialog'),command=byId('command');
let selected, snapshot, previous, tab='Overview', file, busy=false, again=false, connected=false;
let runs=[], resuming;

async function request(path,data){
  const headers={'X-ReviewLoop':sessionStorage.getItem('key')||''};
  const options={headers,cache:'no-store',signal:AbortSignal.timeout(20000)};
  if(data){
    headers['Content-Type']='application/json';
    options.method='POST';
    options.body=JSON.stringify(data);
  }
  const response=await fetch('/api/'+path,options);
  if(response.status===403) throw Error('Session unavailable. Start a new dashboard with reviewloop ui.');
  if(response.status===202) return {};
  const result=await response.json();
  if(!response.ok) throw Error(result.error||'Run unavailable');
  return result;
}

function paged(title,load,empty){
  const log=row(title);
  const output=el('pre','Loading…');
  const more=action('Load more',()=>next());
  let offset=0;
  async function next(){
    more.disabled=true;
    try{
      const page=await load(offset);
      if(!log.isConnected) return;
      if(!offset) output.textContent='';
      output.textContent+=page.text||empty;
      offset=page.next;
      more.hidden=offset<0;
    }catch(error){
      if(!offset) output.textContent=error.message;
      else more.textContent='Retry · '+error.message;
    }finally{more.disabled=false}
  }
  log.append(output,more);
  panel.append(log);
  next();
  return log;
}
function showDiff(run){
  paged('Tracked changes from '+snapshot.state.ReviewBase,offset=>request('run/'+run.id+'/diff?offset='+offset),'No tracked changes.');
}
function files(pattern,preferred){
  const {files,run}=snapshot;
  const list=files.filter(f=>pattern.test(f));
  if(!list.length){panel.append(el('p','No matching files yet.'));return}
  const choice=el('select');
  choice.setAttribute('aria-label','View evidence');
  for(const name of list) choice.add(new Option(name,name));
  if(list.includes(file)) choice.value=file;
  else if(list.includes(preferred)) choice.value=preferred;
  else if(list.includes('terminal.log')) choice.value='terminal.log';
  const actions=el('div',null,'line evidence');
  const button=action('Refresh evidence',show);
  actions.append(choice,button);
  panel.append(actions);
  let log;
  function show(){
    log?.remove();
    file=choice.value;
    const index=files.indexOf(file);
    log=paged('',offset=>request('run/'+run.id+'/files/'+index+'?offset='+offset+'&name='+encodeURIComponent(files[index])),'(empty)');
  }
  choice.onchange=show;
  show();
}

function renderPanel(keep){
  const old=keep?[...panel.querySelectorAll('details')]:[];
  const identity=d=>d.dataset.call||d.firstChild.textContent;
  const focus=old.find(d=>d.contains(document.activeElement));
  const open=new Map(old.filter(d=>d.open).map(d=>[identity(d),d.querySelector('pre')?.scrollTop||0]));
  const anchor=panel.querySelector('select')===document.activeElement;
  panel.replaceChildren();
  section(tab,snapshot);
  for(const item of panel.querySelectorAll('details')){
    const key=identity(item);
    if(open.has(key)){
      item.open=true;
      item.ontoggle();
      item.querySelector('pre').scrollTop=open.get(key);
    }
    if(focus&&identity(focus)===key) item.firstChild.focus({preventScroll:true});
  }
  if(anchor) panel.querySelector('select')?.focus({preventScroll:true});
}
function openTab(name,callId){
  if(!snapshot) return;
  tab=name;
  file=null;
  for(const button of byId('tabs').children) button.setAttribute('aria-pressed',button.textContent===name);
  renderPanel(false);
  const call=callId&&[...panel.querySelectorAll('details')].find(item=>item.dataset.call===callId);
  if(call) call.open=true;
  const target=call?.firstChild||byId('tabs').querySelector('[aria-pressed=true]');
  target.focus({preventScroll:true});
  target.scrollIntoView({block:'nearest',inline:'nearest'});
}
for(const name of sections) byId('tabs').append(action(name,()=>openTab(name)));

function controls(){
  const run=snapshot?.run;
  if(!run) return;
  const terminal=['failed','completed'].includes(run.status);
  const paused=run.status==='paused';
  byId('control').hidden=terminal;
  const starting=resuming===run.id;
  byId('control').disabled=!connected||starting||(!run.processAlive&&!paused&&run.status!=='limit_reached');
  const pause=byId('pause');
  pause.hidden=run.status!=='running'||!run.processAlive;
  pause.disabled=!connected||snapshot.pending.some(r=>r.Kind==='pause');
  const resume=byId('resume');
  resume.hidden=run.processAlive||(!paused&&run.status!=='limit_reached');
  resume.disabled=!connected||starting;
  resume.replaceChildren(icon('resume'),run.pauseId?'Release & resume':'Resume');
  byId('control').classList.toggle('primary',resume.hidden);
}
function display(detail){
  const {run,state:s,pending}=detail;
  if(resuming===run.id && (run.processAlive||run.status!==snapshot?.run.status||run.pauseId!==snapshot?.run.pauseId)){
    byId('notice').replaceChildren();
    resuming=null;
  }
  if(['completed','failed'].includes(run.status)) byId('notice').replaceChildren();
  const key=JSON.stringify([run.id,run.status,run.stage,run.updated,run.processAlive,detail.files,pending]);
  snapshot=detail;
  controls();
  if(previous===key) return;
  byId('title').textContent=label(run);
  byId('state').replaceChildren(badge(run));
  byId('branch').replaceChildren(icon('branch'),el('span',run.branch),icon('arrow'),el('span',s.ReviewBase),
    action('#'+run.id.slice(0,7),()=>openTab('Diagnostics'),'run-id'));
  byId('branch').title=run.repo;
  attention(run,s,pending);
  if(!previous) openTab('Overview');
  else renderPanel(true);
  previous=key;
  byId('detail').hidden=false;
}

function list(){
  const nav=byId('runs');
  const filter=byId('filter');
  const query=filter.value.trim().toLowerCase();
  filter.hidden=runs.length<5&&!filter.value;
  byId('count').textContent=runs.length;
  const visible=runs.filter(r=>[r.repo,r.branch,r.id,r.status].some(v=>v.toLowerCase().includes(query)));
  const old=new Map([...nav.querySelectorAll('button')].map(button=>[button.dataset.id,button]));
  for(const node of nav.querySelectorAll('p')) node.remove();
  for(const run of visible){
    let button=old.get(run.id);
    if(!button){
      button=action('',()=>select(run.id));
      button.dataset.id=run.id;
      nav.append(button);
    }
    old.delete(run.id);
    button.title=run.repo;
    button.setAttribute('aria-current',run.id===selected);
    const duplicate=runs.some(r=>r.id!==run.id&&label(r)===label(run)&&r.branch===run.branch);
    const key=[run.status,run.stage,run.processAlive,run.cycle,duplicate].join('|');
    if(button.dataset.status!==key){
      button.dataset.status=key;
      const branch=el('small');
      branch.append(icon('branch'),run.branch);
      const status=el('div',null,'line');
      status.append(badge(run),el('small','#'+run.id.slice(0,7)));
      button.replaceChildren(el('strong',label(run)),branch);
      if(duplicate) button.append(el('div',run.repo.split(/[\\/]/).at(-2)||run.repo,'context'));
      button.append(status);
    }
  }
  for(const button of old.values()) button.remove();
  if(!visible.length) nav.append(el('p',query?'No matching runs.':'No active runs.'));
}
byId('filter').oninput=list;
function select(id){
  if(selected===id&&snapshot) return;
  selected=id;
  resuming=null;
  snapshot=null;
  previous=null;
  byId('notice').textContent='';
  byId('detail').hidden=true;
  list();
  refresh();
}
async function refresh(){
  if(busy){again=true;return}
  busy=true;
  try{
    runs=await request('runs');
    // Keep the last outcome readable instead of silently switching the target
    // of an intervention when a worker finishes.
    selected??=runs[0]?.id;
    const id=selected;
    list();
    byId('empty').hidden=!!runs.length;
    if(id && !(snapshot && ['completed','failed'].includes(snapshot.run.status)
        && !runs.some(r=>r.id===id))){
      const detail=await request('run/'+id);
      if(selected!==id) return;
      connected=true;
      display(detail);
    }
    byId('offline').hidden=true;
    byId('connection').textContent='Local · Connected';
  }catch(error){
    connected=false;
    controls();
    byId('connection').textContent='Disconnected';
    byId('offline').textContent='Updates interrupted. '+error.message+' Retrying automatically.';
    byId('offline').hidden=false;
  }finally{
    busy=false;
    if(again){again=false;refresh()}
  }
}

byId('guide').prepend(icon('guide'));
byId('guide').onclick=()=>byId('help').showModal();
byId('pause').prepend(icon('pause'));
byId('control').prepend(icon('message'));
for(const button of document.querySelectorAll('.close')) button.onclick=()=>button.closest('dialog').close();
byId('copy').onclick=async()=>{
  const snippet=document.querySelector('.snippet code');
  try{
    await navigator.clipboard.writeText(snippet.textContent);
    byId('copy').textContent='Copied';
    setTimeout(()=>byId('copy').textContent='Copy',2000);
  }catch{window.getSelection().selectAllChildren(snippet)}
};
function intervene(mode){
  const {run}=snapshot;
  if(dialog.dataset.run!==run.id){
    command.reset();
    delete command.dataset.pending;
  }
  dialog.dataset.run=run.id;
  byId('destination').textContent=run.repo+' · '+run.branch+' · #'+run.id.slice(0,7);
  byId('error').textContent='';
  byId('action').value=mode;
  byId('action').onchange();
  dialog.showModal();
}
byId('control').onclick=()=>intervene('message');
byId('pause').onclick=()=>intervene('pause');
byId('action').onchange=()=>{
  const mode=byId('action').value;
  byId('recipients').hidden=mode!=='message';
  byId('boundary').hidden=mode!=='pause';
  byId('prompt').textContent=mode==='message'?'Evidence or instruction':'Reason';
  byId('hint').textContent=({
    pause:'The current command finishes first. Only you or an agent you authorize can release this pause.',
    critic:'Ask for feedback on how the team works at the next eligible round boundary.',
    reassess:'The Architect will reconsider the evidence before further fixing, commit or completion.',
    message:'Each recipient gets the message on its next call. Require delivery if it must be considered.'
  })[mode];
  byId('send').textContent=mode==='pause'?'Request pause':'Send request';
};
command.onsubmit=async e=>{
  e.preventDefault();
  const mode=byId('action').value,id=dialog.dataset.run;
  const target=mode==='message'?new FormData(command).getAll('role').join(','):mode==='pause'?byId('at').value:null;
  if(mode==='message'&&!target){byId('error').textContent='Choose at least one recipient.';return}
  const body={action:mode,message:byId('message').value,target,required:mode==='message'&&byId('required').checked};
  if(!body.message.trim()){byId('error').textContent='Enter a reason or evidence.';return}
  if(!connected||id!==selected){byId('error').textContent='Wait for a connection to this run.';return}
  if(command.dataset.pending!==JSON.stringify(body)){
    command.dataset.pending=JSON.stringify(body);
    command.dataset.id=crypto.randomUUID();
  }
  for(const control of command.elements) control.disabled=true;
  dialog.oncancel=event=>event.preventDefault();
  try{
    await request('run/'+id+'/actions',{...body,requestId:command.dataset.id});
    byId('notice').replaceChildren('Request published. ',jump('Interventions','Track delivery'));
    command.reset();
    delete command.dataset.pending;
    dialog.close();
    refresh();
  }catch(err){byId('error').textContent=err.message}
  finally{
    dialog.oncancel=null;
    for(const control of command.elements) control.disabled=false;
  }
};
byId('resume').onclick=async()=>{
  const run=snapshot.run;
  const verb=run.pauseId?'Release the user pause and resume':'Resume';
  if(!confirm(verb+' '+run.repo+' on '+run.branch+' (#'+run.id.slice(0,7)+')?')) return;
  resuming=run.id;
  controls();
  try{
    await request('run/'+run.id+'/actions',{action:'resume',target:run.pauseId,message:''});
    if(resuming!==run.id) return;
    byId('notice').textContent='Resume requested. Checking the worker…';
    setTimeout(()=>{
      if(resuming!==run.id) return;
      resuming=null;
      byId('notice').textContent='Worker start unconfirmed. Check Diagnostics before trying again.';
      controls();
    },20000);
  }catch(e){
    if(resuming===run.id){
      resuming=null;
      byId('notice').textContent=e.message;
      controls();
    }
  }
};
refresh();
setInterval(refresh,2200);
