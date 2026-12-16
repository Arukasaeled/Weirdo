import './task-review.css';
import {call} from './bridge';
import {button,dialog,el,icon,labeledButton} from './ui';
import type {SessionInfo} from './types';

interface ReviewFile {
  path:string;
  bytes:number;
  modified:string;
  kind:'text'|'report'|'file';
}
interface Listing {cwd:string;files:ReviewFile[];partial:boolean;git:boolean}
type Detail = {text:string;truncated?:boolean} | {format:'JUnit'|'TRX';counts:Record<string,number>};

const date = new Intl.DateTimeFormat('zh-CN',{month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit'});
const size = (n:number)=>n<1024 ? n+' B' : n<1048576 ? (n/1024).toFixed(1)+' KiB' : (n/1048576).toFixed(1)+' MiB';
const errorText = (reason:unknown)=>reason instanceof Error ? reason.message : String(reason);

// Only chart a complete, unquoted two-column series with a header and nonnegative values.
function csvChart(text:string) {
  if(text.includes('"'))return;
  const [header,...rows]=text.trim().split(/\r?\n/).map(line=>line.split(',').map(cell=>cell.trim()));
  if(header.length!==2||!header[0]||!header[1]||Number.isFinite(Number(header[1]))||!rows.length||rows.length>12)return;
  if(!rows.every(([label,value,...rest])=>label&&!rest.length&&/^\d+(?:\.\d+)?$/.test(value)&&Number.isFinite(Number(value))))return;
  const max=Math.max(...rows.map(row=>Number(row[1])));
  if(max===0)return;
  const chart=el('figure','review-chart');
  chart.append(el('figcaption','',header.join(' · ')));
  for(const [label,value] of rows){
    const row=el('div'),bar=el('span'),fill=el('i');
    fill.style.width=(Number(value)/max*100)+'%';
    bar.append(fill);
    row.append(el('span','',label),bar,el('span','',value));
    chart.append(row);
  }
  return chart;
}

function renderDetail(container:HTMLElement,file:ReviewFile,data:Detail,diff:boolean) {
  container.replaceChildren();
  if('counts' in data){
    const labels:Record<string,string>={total:'总计',passed:'通过',failed:'失败',errors:'错误',skipped:'跳过',notExecuted:'未执行'};
    const list=el('dl','review-counts');
    for(const [key,value] of Object.entries(data.counts)){
      const problem=value>0&&(key==='failed'||key==='errors');
      list.append(el('dt','',labels[key]),el('dd',problem?'error-text':'',String(value)));
    }
    container.append(el('strong','',data.format+' 测试报告'),list,el('p','review-note','仅显示文件中已有的汇总值，未重新运行测试。'));
    return;
  }
  if(diff)container.append(el('p','review-note','Git HEAD → 当前文件 · 忽略换行符格式'));
  if(!data.text){
    container.append(el('p','review-message',diff?'文本内容与 HEAD 相同。':'空文件'));
    return;
  }
  if(data.truncated)container.append(el('p','review-note','仅显示开头 32 KiB，内容已截断。'));
  else if(!diff&&/\.csv$/i.test(file.path)){
    const chart=csvChart(data.text);
    if(chart)container.append(chart);
  }
  const pre=el('pre','review-code');
  if(diff){
    for(const line of data.text.replace(/\r?\n$/,'').split(/\r?\n/)){
      pre.append(el('span',line.startsWith('+')?'review-add':line.startsWith('-')?'review-remove':'',line+'\n'));
    }
  }else pre.textContent=data.text;
  container.append(pre);
}

export function reviewTask(session:SessionInfo):void {
  const modal=dialog('查看成果',true);
  modal.element.classList.add('task-review');
  const scope=el('div','review-scope'),summary=el('div'),folder=el('div','truncate');
  const refresh=labeledButton('刷新',()=>void load(),'refresh','small-button');
  summary.append(el('strong','truncate',session.title),folder);
  scope.append(icon('folder'),summary,refresh);
  const note=el('p','review-note'),content=el('div','review-content');
  modal.body.append(scope,note,content);
  const list=el('div','review-list'),panel=el('section','review-panel');
  const toolbar=el('div','review-toolbar'),preview=el('div','review-preview');
  preview.tabIndex=0;
  preview.setAttribute('aria-label','文件内容');
  panel.append(toolbar,preview);

  const checked=new Set<string>();
  const count=el('span','review-note');
  const mark=button('标记已核对',()=>{
    if(!selected)return;
    const path=selected.file.path;
    if(checked.has(path))checked.delete(path);else checked.add(path);
    updateMark();
  },undefined,'secondary');
  let selected:{file:ReviewFile;row:HTMLButtonElement}|undefined;
  let listing:Listing;
  let request=0;

  function updateMark(){
    count.textContent='已核对 '+checked.size+' / '+listing.files.length+' · 刷新或关闭后清除';
    mark.disabled=!selected;
    const done=!!selected&&checked.has(selected.file.path);
    selected?.row.classList.toggle('review-checked',done);
    mark.textContent=done?'撤销核对':'标记已核对';
    mark.title=mark.textContent;
    mark.setAttribute('aria-label',mark.textContent);
  }

  function message(target:HTMLElement,text:string,error=false){
    const p=el('p','review-message'+(error?' error-text':''),text);
    p.setAttribute('role',error?'alert':'status');
    target.replaceChildren(p);
  }

  async function show(file:ReviewFile,row:HTMLButtonElement,diff=false){
    const id=++request;
    const toggling=toolbar.contains(document.activeElement);
    selected?.row.setAttribute('aria-pressed','false');
    selected={file,row};
    row.setAttribute('aria-pressed','true');
    updateMark();
    const name=el('strong','truncate',file.path);
    name.title=file.path;
    toolbar.replaceChildren(name);
    if(file.kind==='text'&&listing.git&&file.bytes<=32768){
      const toggle=labeledButton(diff?'预览':'Git Diff',()=>void show(file,row,!diff),diff?'file':'branch','small-button');
      toolbar.append(toggle);
      if(toggling)toggle.focus();
    }
    preview.scrollTop=0;
    if(file.kind==='file'){
      message(preview,'此格式仅显示文件信息。');
      preview.prepend(el('p','review-note',size(file.bytes)+' · '+new Date(file.modified).toLocaleString()));
      return;
    }
    message(preview,diff?'正在对比 Git HEAD…':'正在读取…');
    try{
      const data=await call<Detail>('task.review',{sessionId:session.id,cwd:listing.cwd,path:file.path,modified:file.modified,diff});
      if(id===request&&modal.element.open)renderDetail(preview,file,data,diff);
    }catch(reason){
      if(id===request&&modal.element.open)message(preview,errorText(reason),true);
    }
  }

  async function load(){
    ++request;
    refresh.disabled=true;
    checked.clear();
    selected=undefined;
    modal.footer.replaceChildren();
    folder.textContent=session.cwd;
    note.textContent='列出会话启动后修改的文件，可能包含你和其他程序的改动。';
    message(content,'正在检查任务目录…');
    try{
      listing=await call<Listing>('task.review',{sessionId:session.id});
      if(!modal.element.open)return;
      folder.title=folder.textContent=listing.cwd;
      if(listing.partial)note.append(' 扫描范围有限，列表可能不完整。');
      if(!listing.files.length){
        message(content,'检查范围内没有符合条件的近期文件。');
        return;
      }
      list.replaceChildren();
      for(const file of listing.files){
        const row=button(file.path,()=>void show(file,row),'file','review-row');
        const label=el('span'),name=el('b','truncate',file.path.split('/').pop());
        const dir=file.path.slice(0,file.path.lastIndexOf('/')+1);
        const meta=el('small','truncate',date.format(new Date(file.modified))+' · '+size(file.bytes));
        label.append(name);
        if(dir)label.append(el('small','truncate',dir));
        label.append(meta);
        row.append(label,icon('check',14));
        row.setAttribute('aria-pressed','false');
        list.append(row);
      }
      toolbar.replaceChildren();
      message(preview,'选择文件查看详情。内容仅在本机读取，不运行项目脚本。');
      content.replaceChildren(list,panel);
      modal.footer.append(count,mark);
      updateMark();
    }catch(reason){
      message(content,errorText(reason),true);
    }finally{refresh.disabled=false;}
  }

  void load();
}
