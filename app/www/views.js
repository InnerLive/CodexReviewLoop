'use strict';
const byId=id=>document.getElementById(id);
const panel=byId('panel');
const sections=['Overview','Goal','Findings','Roles','Changes','Tests','Interventions','Diagnostics'];
const points={AfterRole:'After the current role',AfterRound:'After this review round',
  BeforeCommit:'Before commit preparation',BeforeCompletion:'Before completion',CommitRecovery:'During commit recovery'};
const phases={orientation:'Goal',review:'Review',classify:'Classify',advice:'Plan',fix:'Fix',
  assessment:'Assess',completion:'Goal check',critique:'Critique',lessons:'Lessons'};
const stages={
  initialized:'Preparing review',reviewing:'Reviewing changes',classifying:'Checking the review result',
  planning:'Planning the repair',strategy_ready:'Preparing a fix',testing:'Testing the fix',
  tested:'Test decision recorded',verified:'Fix accepted',committing:'Saving the verified commit',
  fix_committed:'Repair round finished',review_round_requested:'Patch saved for another review',
  clean_review:'Clean review recorded',completion_assessment:'Checking the overall goal',
  completion_gates:'Checking the repository',completing:'Final checks',completed:'Review complete',
  lessons_learned_analyzing:'Looking for lessons',lessons_learned_completed:'Retrospective complete'
};
const icons={
  round:'M21 11a9 9 0 0 0-16-5L3 9m0-6v6h6M3 13a9 9 0 0 0 16 5l2-3m0 6v-6h-6',
  finding:'M12 3a9 9 0 1 0 .01 0M12 8v5m0 3v.2',
  commit:'M2 12h6m8 0h6M12 8a4 4 0 1 0 .01 0',
  clean:'m2 12 5 5L18 6m-7 9 3 2 8-9', check:'m4 12 5 5L20 6',
  branch:'M6 3a3 3 0 1 0 .01 0M6 15a3 3 0 1 0 .01 0M18 3a3 3 0 1 0 .01 0M6 9v6c0-5 12 0 12-6',
  message:'M4 4h16v13H9l-5 4zM8 9h8m-8 4h5',pause:'M8 5v14m8-14v14',
  resume:'M6 4v16l13-8z', arrow:'M4 12h15m-6-6 6 6-6 6',
  test:'M9 3h6m-5 0v7L4 20h16l-6-10V3M8 14h8',
  guide:'M12 3a9 9 0 1 0 .01 0M9 9a3 3 0 1 1 4 3l-1 1v1m0 2.5v.1'
};
function icon(name){
  const svg=document.createElementNS('http://www.w3.org/2000/svg','svg');
  const path=document.createElementNS(svg.namespaceURI,'path');
  svg.setAttribute('viewBox','0 0 24 24');
  svg.setAttribute('aria-hidden','true');
  svg.setAttribute('class','icon');
  path.setAttribute('d',icons[name]);
  svg.append(path);
  return svg;
}
function el(tag,text,cls){
  const node=document.createElement(tag);
  if(text!=null) node.textContent=text;
  if(cls) node.className=cls;
  return node;
}
function action(text,fn,cls){
  const button=el('button',text,cls);
  button.onclick=fn;
  return button;
}
function jump(section,text){
  const button=action(text,()=>openTab(section),'link');
  button.append(icon('arrow'));
  return button;
}
const label=run=>run.repo.split(/[\\/]/).pop()||run.repo;
const time=iso=>new Date(iso).toLocaleTimeString([], {hour:'2-digit',minute:'2-digit',second:'2-digit'});
const plain=value=>value?.replaceAll('_',' ')||'';
function statusLabel(run){
  let [text,tone]={
    running:run.processAlive?['Running','live']:['Activity unconfirmed','wait'],
    paused:[run.processAlive?'Stopping':'Paused','wait'],
    limit_reached:['Round limit','wait'],failed:['Failed','bad'],completed:['Completed','live']
  }[run.status]||[plain(run.status),''];
  return [t(text),tone];
}
function badge(run){
  const [text,tone]=statusLabel(run);
  return el('span',text,'tag '+tone);
}
function row(title,body,cls='box'){
  const node=el('div',null,cls);
  if(title) node.append(el('h3',title));
  if(body) node.append(el('p',body));
  return node;
}
function details(title,value,summary){
  if(value==null) return;
  const item=el('details'),head=el('summary',title);
  if(summary) head.append(el('span',summary,'description'));
  item.append(head);
  item.ontoggle=()=>{
    if(item.open && !item.querySelector('pre'))
      item.append(el('pre',typeof value==='string'?value:JSON.stringify(value,null,2)));
  };
  panel.append(item);
}
function decision(call){
  if(!call.Success) return call.FailureReason||t('Call failed');
  const result=call.StructuredResult;
  if(!result) return call.FinalMessage||t('Completed');
  if(call.Role==='Critic') return [result.reviewerFeedback,result.architectFeedback,result.fixerFeedback].filter(Boolean).join(' ');
  if(call.Role==='ReviewClassifier') return result.hasFindings?t('Review contains findings.'):t('No findings identified.');
  return result.summary||result.goal?.statement||t('Completed');
}
const phase=c=>t(phases[c.Phase]||c.Role);
const roleName=c=>['Reviewer','Fixer','Critic'].includes(c.Role)?t(c.Role):t(c.Role)+' · '+phase(c);
const roleTitle=c=>roleName(c)+(c.ReviewCycle?' · '+t('Round {0}',c.ReviewCycle.toLocaleString()):'');
const roleDuration=c=>Math.max(0,Date.parse(c.FinishedAt)-Date.parse(c.StartedAt))||0;
function duration(ms){
  const unit=(amount,unit)=>amount.toLocaleString(undefined,{style:'unit',unit,unitDisplay:'narrow'});
  if(ms<1000) return unit(ms,'millisecond');
  const seconds=unit(Math.floor(ms/1000%60),'second');
  return ms<60000?seconds:unit(Math.floor(ms/60000),'minute')+' '+seconds;
}
const checkName=name=>name==='Targeted regression test'?t('Targeted regression test'):name;
function current(run,s){
  if(run.status==='failed') return t('Review stopped');
  if(run.status==='paused') return t(stages[run.stage])||t('Safe stop');
  if(run.status==='limit_reached') return t('Review budget used');
  if(run.status==='running'&&!run.processAlive) return t('Last saved step')+' · '+(t(stages[run.stage])||plain(run.stage));
  const active=s.ActiveRoleCall;
  if(s.ActiveHostGateRecovery?.Name) return checkName(s.ActiveHostGateRecovery.Name);
  if(active) return t(active.Role)+' · '+({
    orientation:t('Clarifying the goal'),review:t('Reviewing changes'),classify:t('Checking the review result'),
    advice:t('Planning a repair'),fix:t('Editing files'),assessment:t('Assessing the fix'),completion:t('Checking the goal'),
    critique:t('Evaluating working practices'),lessons:t('Looking for lessons')
  }[active.Phase]||phase(active));
  return t(stages[run.stage])||plain(run.stage);
}
function attention(run,s,pending){
  const area=byId('attention');
  area.replaceChildren();
  if(run.status==='paused'){
    const pause=s.Operator.Pause;
    const reasons=s.Operator.Requests.filter(r=>pause.RequestIds.includes(r.Id));
    const box=row((run.pauseId?t('User pause'):t('Agent pause'))+' · '+t(points[pause.At]),
      reasons.map(r=>r.Message).join('\n'),'banner wait');
    if(reasons.some(r=>r.Missed)) box.append(el('p',t('The requested point had passed. The loop stopped at the next safe point.')));
    if(run.pauseId) box.append(el('small',t('Only you or an agent you explicitly authorize can release this pause.')));
    area.append(box);
  }else if(s.BlockedReason) area.append(row(t('Review stopped'),s.BlockedReason,'banner bad'));
  else if(run.status==='limit_reached') area.append(row(t('Round limit reached'),t('Resume to continue with a fresh round budget. Saved work is preserved.'),'banner wait'));
  else if(run.status==='running'&&!run.processAlive)
    area.append(row(t('Worker not detected'),t('Showing the last checkpoint. Check Diagnostics before restarting from the terminal.'),'banner wait'));
  const pause=pending.find(r=>r.Kind==='pause');
  if(pause) area.append(row(t('Pause requested')+' · '+t(points[pause.PauseAt]),pause.Message,'banner wait'));
}

// A review can loop back or skip steps. Draw the recorded sequence only.
function timeline(run,s,calls){
  const chart=el('section',null,'box chart');
  const header=el('div',null,'line');
  header.append(el('h2',t('Run timeline')),jump('Roles',t('All calls')));
  chart.append(header);
  const trail=el('ol',null,'trail');
  const active=s.ActiveRoleCall;
  function step(name,value,status,glyph,fn){
    const li=el('li',null,status);
    const button=action('',fn);
    const node=el('span',null,'node');
    node.append(icon(glyph));
    button.append(node,el('strong',name),el('small',value));
    li.append(button);
    trail.append(li);
    return button;
  }
  for(const c of calls.slice(-5)){
    const button=step(phase(c),duration(roleDuration(c)),c.Success?'done':'bad',c.Success?'check':'finding',
      ()=>openTab('Roles',c.CallId));
    button.title=roleTitle(c)+' · '+(c.Success?t('Call finished'):t('Call failed'));
    button.setAttribute('aria-label',button.title);
  }
  const short=run.status==='paused'?t('Paused'):run.status==='limit_reached'?t('Limit'):run.status==='failed'?t('Failed'):
    run.status==='completed'?t('Complete'):active?phase(active):run.stage==='testing'?t('Test'):s.ActiveHostGateRecovery?t('Checks'):t('Next');
  const glyph=run.status==='paused'?'pause':run.status==='completed'?'check':run.status==='failed'?'finding':
    s.ActiveHostGateRecovery?'test':'round';
  const tone=run.status==='failed'?'bad':run.status==='paused'||run.status==='limit_reached'?'wait':'';
  const here=step(short,run.status==='running'&&run.processAlive?t('Now'):t('Last step'),'now '+tone,
    glyph,()=>openTab(active?'Roles':s.ActiveHostGateRecovery?'Tests':run.status==='paused'?'Interventions':'Diagnostics'));
  here.setAttribute('aria-current','step');
  const footer=el('div',null,'line checkpoint');
  footer.append(el('strong',current(run,s)));
  const test=s.LastFixerResult?.testExecution;
  if(test&&!s.ActiveHostGateRecovery) footer.append(jump('Tests',test.Passed?t('Targeted test passed'):t('Targeted test failed')));
  const stamp=el('small',t('Saved {0}',time(run.updated)));
  stamp.title=new Date(run.updated).toLocaleString();
  footer.append(stamp);
  chart.append(trail,footer);
  panel.append(chart);
}
function overview(run,s,calls,open,pending){
  const metrics=el('div',null,'metrics');
  for(const [key,name,value,section] of [
    ['round','Review round',run.cycle,'Roles'],['finding','Open findings',open.length,'Findings'],
    ['commit','Commits',s.LoopCommits.length,'Changes'],['clean','Clean passes',run.clean,'Diagnostics']
  ]){
    const cell=action('',()=>openTab(section),key);
    cell.append(icon(key),el('span',t(name)),el('strong',value.toLocaleString()));
    metrics.append(cell);
  }
  panel.append(metrics);
  timeline(run,s,calls);
  const columns=el('div',null,'columns');
  function card(name,link,caption){
    const box=el('section',null,'box'),header=el('div',null,'line');
    header.append(el('h2',t(name)),jump(link,t(caption)));
    box.append(header);
    columns.append(box);
    return box;
  }
  const work=card('Open findings','Findings','View all');
  if(!open.length) work.append(el('p',t('No open findings recorded.')));
  for(const f of open.slice(0,3)) work.append(row(f.Title,f.Description,'entry'));
  const paths=s.ChangedPaths||[];
  if(paths.length) work.append(jump('Changes',t(paths.length===1?'{0} changed file':'{0} changed files',paths.length.toLocaleString())));
  else if(s.LoopCommits.length) work.append(jump('Changes',t('Inspect commits')));
  const recent=card('Recent decisions','Roles','History');
  if(!calls.length) recent.append(el('p',t('Waiting for the first role result.')));
  for(const c of calls.slice(-3).reverse()) recent.append(row(roleName(c),decision(c),'entry'));
  const requests=card('Interventions','Interventions','Track requests');
  if(pending.length){
    for(const r of pending.slice(0,3)) requests.append(row(requestTitle(r),r.Message||r.Reason,'entry'));
  }else if(s.Operator.Requests.length){
    for(const r of s.Operator.Requests.slice(-2).reverse()) requests.append(row(requestTitle(r),r.Message||r.Rejection,'entry'));
  }else requests.append(el('p',t('No requests waiting.')));
  const goal=card('Goal','Goal','View work');
  goal.append(el('p',s.ArchitectWork?.Goal?.statement||s.TaskContext||t('The Architect will establish the goal.')));
  panel.append(columns);
}
function requestTitle(r){
  const title={message:'Evidence',pause:'Pause',critic_request:'Critic feedback',architect_reassessment:'Reassessment'}[r.Kind]||'Request';
  const delivery=r.Deliveries?.map(d=>t(d.Role)+' · '+t(d.Status)).join(', ');
  return [t(title),t(r.Status)||delivery,r.PendingTo?.map(v=>t(v)).join(', ')||(!delivery&&r.To?.map(v=>t(v)).join(', ')),t(points[r.PauseAt])].filter(Boolean).join(' · ');
}
function roleChart(calls){
  const totals=new Map();
  for(const c of calls) totals.set(c.Role,(totals.get(c.Role)||0)+roleDuration(c));
  const sum=[...totals.values()].reduce((a,b)=>a+b,0);
  if(!sum) return;
  const chart=row(t('Time in recorded calls'));
  for(const [role,total] of totals){
    const line=el('div',null,'bar');
    const bar=el('meter');
    bar.max=sum;
    bar.value=total;
    bar.setAttribute('aria-label',t(role));
    line.append(el('span',t(role)),bar,el('small',duration(total)));
    chart.append(line);
  }
  panel.append(chart);
}
function section(name,{run,state:s,pending}){
  const calls=s.RoleCalls||[], findings=s.Findings||[];
  const open=findings.filter(f=>s.ActiveFindingIds?.includes(f.Id));
  const active=s.ActiveRoleCall;
  const test=s.LastFixerResult?.testExecution;
  const gate=s.ActiveHostGateRecovery;
  switch(name){
    case 'Overview': overview(run,s,calls,open,pending); break;
    case 'Goal':
      panel.append(row(t('Original assignment'),s.TaskContext||t('Inferred from the repository and changes.')));
      panel.append(row(t('Shared goal'),s.ArchitectWork.Goal?.statement||t('Waiting for the Architect.')));
      details(t('Goal sources and uncertainties'),s.ArchitectWork.Goal);
      for(const order of s.ArchitectWork.Orders)
        details(t(order.status)+' · '+order.objective,order,order.outcomeEvidence||order.doneWhen);
      details(t('Overall assessment'),s.ArchitectWork.OverallAssessment);
      break;
    case 'Findings':
      if(!findings.length) panel.append(row(t('No findings recorded')));
      for(const f of [...open,...findings.filter(f=>!open.includes(f)).reverse()])
        details((open.includes(f)?t('Active'):t('History')+' · '+t(f.Status))+' · '+f.Title,f,f.Description);
      details(t('Latest review'),s.LastReview);
      details(t('Last repair'),s.LastFixerResult);
      break;
    case 'Roles':
      if(active) details(t('Active')+' · '+t(active.Role),active,phase(active)+' · '+active.Model);
      roleChart(calls);
      for(const c of calls.slice().reverse()){
        details(roleTitle(c)+' · '+duration(roleDuration(c)),c,decision(c));
        panel.lastChild.dataset.call=c.CallId;
      }
      files(/\.instructions\.txt$/);
      break;
    case 'Changes':
      panel.append(row(t('Verified commits'),s.LoopCommits.join('\n')||t('No commits yet.')));
      if(s.ChangedPaths?.length) panel.append(row(t('Files at the last checkpoint'),s.ChangedPaths.join('\n')));
      details(t('Prepared commit'),s.PendingCommit,s.PendingCommit?.Message);
      showDiff(run);
      break;
    case 'Tests':
      if(gate) details(t('Current check')+' · '+checkName(gate.Name),gate,gate.Executable);
      if(test) details(t('Targeted test')+' · '+(test.Passed?t('Passed'):t('Failed')),test,test.FilePath+' · '+t('Exit {0}',test.ExitCode));
      if(s.LastCommand) details(t('Last check')+' · '+checkName(s.LastCommand.Name)+' · '+t('Exit {0}',s.LastCommand.ExitCode),s.LastCommand,s.LastCommand.Excerpt);
      if(!gate&&!test&&!s.LastCommand) panel.append(row(t('No recorded checks yet')));
      files(/(?:^|-)gate-/,(gate||s.LastCommand)?.LogPath?.split(/[\\/]/).pop());
      break;
    case 'Interventions':
      for(const r of pending.filter(r=>r.Source==='mailbox')) details(requestTitle(r),r,r.Message||r.Reason);
      for(const r of s.Operator.Requests.slice().reverse()) details(requestTitle(r),r,r.Message||r.Rejection);
      if(!panel.childElementCount) panel.append(row(t('No requests yet'),t('Use Intervene to send evidence or request feedback.')));
      details(t('Pause checkpoint'),s.Operator.Pause);
      break;
    case 'Diagnostics':
      panel.append(row(t('Repository'),run.repo+'\n'+run.branch+' · '+run.id));
      details(t('Process and checkpoint'),run,run.root);
      details(t('Execution'),{models:s.ModelSettings,base:s.ReviewBaseCommit,head:s.CurrentHead,lessons:s.LessonsLearned,
        started:s.CreatedAt,attempt:s.ActiveFixAttempt},t('Last checkpoint')+' · '+new Date(run.updated).toLocaleString());
      files(/./);
      break;
  }
}
