// The dashboard prepends the bundled translation catalogs to this script.
// English UI copy is the message key. Never look up free text from a run.
const languageChoice=document.getElementById('language');
const names={de:'Deutsch',en:'English',es:'Español',fr:'Français',it:'Italiano',pt:'Português'};
let language='en';
function t(key,...args){
  if(!key) return '';
  const table=translations[language];
  const message=table && Object.hasOwn(table,key)?table[key]:key;
  return args.length?message.replace(/\{(\d+)\}/g,(_,n)=>args[n]):message;
}
function browserLanguage(){
  return preferred(navigator.languages?.length?navigator.languages:[navigator.language]);
}
function preferred(languages){
  for(const tag of languages){
    const code=tag.toLowerCase().split('-')[0];
    if(Object.hasOwn(names,code)) return code;
  }
  return 'en';
}

// Capture only the initial template, before any project or operator data arrives.
// Updating individual text nodes preserves controls, draft text and focus.
const template=[];
const walker=document.createTreeWalker(document.documentElement,NodeFilter.SHOW_TEXT);
while(walker.nextNode()){
  const node=walker.currentNode, key=node.data.trim();
  if(!key || node.parentElement.closest('script,style,code,svg,.brand,#count,.close')) continue;
  const original=node.data;
  template.push(()=>node.data=original.replace(key,()=>t(key)));
}
for(const attr of ['aria-label','placeholder']){
  for(const node of document.querySelectorAll('['+attr+']')){
    const key=node.getAttribute(attr);
    template.push(()=>node.setAttribute(attr,t(key)));
  }
}
for(const [code,name] of Object.entries(names)){
  const option=new Option(name,code);
  option.lang=code;
  languageChoice.add(option);
}

function localize(choice){
  languageChoice.value=choice;
  const automatic=browserLanguage();
  language=choice==='auto'?automatic:choice;
  document.documentElement.lang=language;
  for(const update of template) update();
  languageChoice.options[0].text=t('Automatic')+' · '+names[automatic];
  renderLanguage();
}

async function loadLanguage(){
  const settings=await request('language');
  languageChoice.dataset.saved=settings.language;
  localize(settings.language);
  languageChoice.disabled=false;
}

languageChoice.onchange=async()=>{
  const choice=languageChoice.value;
  languageChoice.disabled=true;
  const error=document.getElementById('language-error');
  error.textContent='';
  try{
    await request('language',{language:choice});
  }catch{
    languageChoice.value=languageChoice.dataset.saved;
    error.textContent=t('Could not save the language.');
    return;
  }finally{languageChoice.disabled=false}
  languageChoice.dataset.saved=choice;
  localize(choice);
};
window.addEventListener('languagechange',()=>{
  if(languageChoice.dataset.saved) localize(languageChoice.dataset.saved);
});
