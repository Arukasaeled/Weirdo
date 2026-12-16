import './tasks.css';
import {call} from './bridge';
import {button,confirm,dialog,el,icon,labeledButton,menu,prompt,toast} from './ui';
import type {AgentProfile,SessionInfo,Workspace} from './types';
import {reviewTask} from './task-review';
import type {Target} from './source-map';

type Anchor = {id:string;version:number;target:Target;hasImage:boolean;changes?:Record<string,unknown>};
type Attachment = {target:Target;image?:string;grant?:Anchor};
type Place = Pick<Workspace,'path'|'name'|'id'>;
interface Actions {
  agents():AgentProfile[];
  projects():Workspace[];
  sessions():SessionInfo[];
  agentIcon(id:string):HTMLElement;
  activity(session:SessionInfo):{label:string;kind:string};
  open(session:SessionInfo):Promise<void>;
  started(session:SessionInfo,place?:Place):void;
  settings():void;
}
const fail=(reason:unknown)=>toast(reason instanceof Error?reason.message:String(reason),true);
const act=(fn:()=>Promise<unknown>)=>{void fn().catch(fail);};
const label=(target:Target)=>[target.app,target.name||target.path||target.role].filter(Boolean).join(' · ');

function describe(parent:HTMLElement,target:Target){
  const list=el('dl','object-properties');
  for(const [key,value] of Object.entries(target)){
    if(value==null)continue;
    list.append(el('dt','',key),el('dd','',typeof value==='object'?JSON.stringify(value):String(value)));
  }
  parent.append(list);
}

export class TaskHome {
  readonly root=el('section','task-home');
  private text=el('textarea','task-input');
  private agent=el('select','task-agent');
  private place?:Place;
  private project=labeledButton('临时空间',()=>this.chooseProject(),'folder','task-project');
  private attachment?:Attachment;
  private candidate?:Target;
  private context=el('div','task-context');
  private receipt=el('div','task-receipt');
  private history=el('div','task-history');
  private send=button('开始任务 · Enter',()=>act(()=>this.start()),'arrow','task-send primary');
  private busy=false;
  private search=el('input','task-filter');
  private count=el('span');
  private options=el('div','task-options');
  private defaultAgent=localStorage.getItem('task-agent');
  private agentKey='';

  constructor(private actions:Actions,private quick:boolean){
    const main=el('div','task-center'),heading=el('div','task-heading');
    const mark=el('img');mark.src='/branding/weirdo-logo.png';mark.alt='';
    heading.append(mark,el('h1','','这次想做什么？'));
    const entry=el('div','task-entry');
    this.text.placeholder='描述任务，或附上你正在看的对象…';
    this.text.setAttribute('aria-label','任务描述');
    this.text.rows=3;
    this.agent.setAttribute('aria-label','选择 Agent');
    this.agent.onchange=()=>{this.defaultAgent=this.agent.value;localStorage.setItem('task-agent',this.agent.value);this.focus();};
    const attach=labeledButton('引用',()=>menu([
      {label:'选择文件…',icon:'file',action:()=>act(()=>this.pickFile())},
      {label:'网页对象 · CDP…',icon:'monitor',action:()=>act(()=>this.pickBrowser())},
      {label:'编辑器位置…',icon:'terminal',action:()=>act(()=>this.pickEditor())},
    ],attach),'plus','task-attach');
    this.options.append(this.agent,this.project,attach,el('kbd','','Enter'),this.send);
    entry.append(this.context,this.text,this.options);
    this.text.onkeydown=e=>{
      if(e.key==='Enter'&&!e.shiftKey&&!e.isComposing&&e.keyCode!==229){
        e.preventDefault();if(!e.repeat)act(()=>this.start());
      }
    };
    this.text.oninput=()=>this.updateSubmit();
    const bar=el('div','task-list-header');
    this.search.type='search';this.search.placeholder='筛选会话';this.search.setAttribute('aria-label','筛选会话');
    this.search.oninput=()=>this.renderRows();
    bar.append(el('strong','','最近会话'),this.count,this.search);
    if(!quick)main.append(heading);
    main.append(entry,this.receipt,bar,this.history);
    if(!quick){
      const tip=el('p','task-shortcut');
      tip.append(el('kbd','','Ctrl + Alt + Space'),' 在其他应用中唤起快速任务');
      main.append(tip);
    }
    this.root.append(main);
    this.refresh();
  }

  focus(){this.text.focus();}
  async wake(){
    const candidate=await call<Target|{error:string}|null>('quick.candidate');
    this.candidate=candidate&&!('error' in candidate)?candidate:undefined;
    this.showContext();
    if(candidate&&'error' in candidate)this.context.append(el('span','muted',candidate.error));
    this.focus();
  }

  refresh(){
    const profiles=this.actions.agents().filter(a=>['claude','codex','gemini'].includes(a.kind));
    const key=JSON.stringify(profiles.map(a=>[a.id,a.name,a.available]));
    if(this.agentKey!==key){
      this.agentKey=key;
      this.agent.replaceChildren();
      for(const profile of profiles){
        const option=el('option','',profile.name+(profile.available?'':' · 未检测到'));
        option.value=profile.id;this.agent.append(option);
      }
      const preferred=profiles.find(a=>a.available&&a.id===this.defaultAgent)||profiles.find(a=>a.available);
      if(preferred)this.agent.value=preferred.id;
      if(!preferred)this.receipt.replaceChildren(labeledButton('未检测到 CLI，配置 Agent',this.actions.settings,'settings'));
    }
    this.renderRows();
    this.updateSubmit();
  }
  private updateSubmit(){
    this.send.disabled=this.busy||!this.text.value.trim()||!this.agent.value;
  }
  private setPlace(place?:Place){
    this.place=place;
    this.project.querySelector('span')!.textContent=place?.name||'临时空间';
    this.project.title=place?.path||'为任务创建独立目录，保留文件以便恢复';
    this.focus();
  }
  private chooseProject(){
    const projects=this.actions.projects().filter(w=>!w.id.startsWith('task-'));
    menu([
      {label:'临时空间',detail:'独立目录，可恢复',icon:'plus',action:()=>this.setPlace()},
      {label:'选择项目目录…',icon:'folder',action:()=>act(async()=>{
        const path=await call<string|null>('dialog.folder');
        if(!path)return;
        const location=await call<{path:string;name:string}>('workspace.resolve',{path});
        this.setPlace(projects.find(p=>p.path.toLowerCase()===location.path.toLowerCase())||{...location,id:crypto.randomUUID()});
      })},
      ...projects.map(w=>({label:w.name,detail:w.path,icon:'folder',action:()=>this.setPlace(w)}))
    ],this.project);
  }

  private async pickFile(){
    const path=await call<string|null>('dialog.file',{path:this.place?.path});
    if(path)this.offer(await call<Target>('context.file',{path}));
  }
  private async pickEditor(){
    const raw=await prompt('引用编辑器位置','粘贴 VS Code「复制路径和行号」的结果，例如 D:\\app\\main.ts:42:8');
    if(!raw)return;
    const match=raw.match(/^(.+?):([1-9]\d{0,7})(?::([1-9]\d{0,6}))?$/);
    if(!match)throw new Error('请使用 文件路径:行号 或 文件路径:行号:列号。');
    const file=await call<Target>('context.file',{path:match[1]});
    this.offer({source:'editor',role:'location',name:file.name,path:file.path,range:{line:+match[2],column:+(match[3]||1)}},true);
  }
  private async pickBrowser(){
    const value=await prompt('引用网页对象','仅连接本机已启用 CDP 的浏览器，读取可见标签页中选中或聚焦的对象。请输入端口。','9222');
    if(value)this.offer(await call<Target>('context.browser',{port:Number(value)}));
  }
  private offer(target:Target,trySourceMap=false){
    const d=dialog('确认引用');
    const details=el('div');
    d.body.append(el('p','settings-description','以下对象会随任务提供给 Agent。请先检查是否包含敏感信息。'),details);
    let shown=target;
    describe(details,shown);
    const attach=labeledButton(this.attachment?'替换引用':'附加对象',()=>{
      this.attachment={target:shown,image};this.candidate=undefined;d.close();this.showContext();this.focus();
    },'check','primary');
    if(trySourceMap&&target.source==='editor')void (async()=>{
      const {resolveSourceMap}=await import('./source-map');
      const mapped=await resolveSourceMap(target);
      if(mapped&&d.element.open){
        shown={...mapped,name:mapped.path?.split('/').pop()};
        details.replaceChildren(el('p','settings-description','Source Map · 精确映射，仅引用源码位置'));describe(details,shown);
        attach.replaceChildren(icon('check'),el('span','','附加映射后的源码'));
      }
    })().catch(()=>{if(d.element.open)details.prepend(el('p','settings-description','Source Map 无法读取，保留编辑器提供的位置。'));});
    let image:string|undefined;
    if(target.source==='uia'&&target.canPreview&&this.quick){
      const crop=labeledButton('预览局部截图',()=>act(async()=>{
        crop.disabled=true;
        try{
          const src=await call<string>('context.preview',target);
          if(!d.element.open)return;
          const preview=el('img','task-crop');preview.src=src;preview.alt='对象局部截图';
          const checkbox=el('input');checkbox.type='checkbox';
          checkbox.onchange=()=>{image=checkbox.checked?src:undefined;};
          const choice=el('label','checkbox-field');choice.append(checkbox,'允许通过 MCP 查询此截图');
          d.body.append(preview,choice);choice.scrollIntoView();crop.remove();
        }finally{crop.disabled=false;}
      }),'monitor','small-button');
      d.footer.append(crop);
    }
    d.footer.append(labeledButton('取消',d.close),attach);
  }
  private showContext(){
    this.context.replaceChildren();
    const a=this.attachment;
    if(a){
      const tag=labeledButton(label(a.target)+(a.image||a.grant?.hasImage?' · 含截图':''),()=>{
        const d=dialog('任务引用');describe(d.body,a.target);
        if(a.image){const img=el('img','task-crop');img.src=a.image;d.body.append(img);}
      },'pin','object-chip');
      this.context.append(tag,button('移除引用',()=>{this.attachment=undefined;this.showContext();this.focus();},'close','icon-button'));
    }
    const candidate=this.candidate;
    if(candidate)this.context.append(labeledButton('引用 '+label(candidate),()=>this.offer(candidate),'plus','object-chip suggested'));
  }

  private async start(){
    const prompt=this.text.value.trim();
    if(this.busy||!prompt||!this.agent.value)return;
    const place=this.place,agentId=this.agent.value,ref=this.attachment;
    this.busy=true;this.text.readOnly=true;this.options.inert=this.context.inert=true;this.updateSubmit();
    const started=performance.now();
    this.receipt.replaceChildren(el('span','muted','正在启动…'));
    try{
      // Let the broker create the reference with the task so a failed launch leaves no orphan.
      const attachment=ref?.grant?{anchorId:ref.grant.id}:{target:ref?.target,image:ref?.image};
      const session=await call<SessionInfo>('task.start',{prompt,agentId,cwd:place?.path,workspaceId:place?.id,...attachment});
      const ms=Math.round(performance.now()-started);
      this.text.value='';this.attachment=undefined;this.candidate=undefined;this.showContext();
      this.actions.started(session,place);
      const open=labeledButton('进入终端',()=>act(async()=>{
        const current=this.actions.sessions().find(item=>item.id===session.id);
        if(current)await this.actions.open(current);
      }),'arrow','small-button');
      open.dataset.startedSession=session.id;
      this.receipt.replaceChildren(icon('check'),el('span','truncate',session.title),el('span','muted',ms+' ms'),open);
      this.receipt.title='从提交到本机进程创建，不代表 Agent 已完成任务';
      this.search.value='';this.renderRows();
    }catch(reason){
      this.receipt.replaceChildren(el('span','error-text',reason instanceof Error?reason.message:String(reason)));
    }finally{
      this.busy=false;this.text.readOnly=false;this.options.inert=this.context.inert=false;this.updateSubmit();this.focus();
    }
  }

  private async handoff(session:SessionInfo){
    if(this.busy)return;
    if(this.text.value.trim()&&!await confirm('切换 Agent','用原任务描述替换当前草稿？','替换'))return;
    const grant=session.anchorId?await call<Anchor>('context.get',{id:session.anchorId}).catch(()=>null):null;
    if(session.anchorId&&!grant&&!await confirm('引用不可用','继续交接任务描述和工作目录？','继续'))return;
    if(this.busy)return;
    this.attachment=grant?{target:grant.target,grant}:undefined;
    this.showContext();
    this.text.value=session.taskPrompt||'';
    const next=this.actions.agents().find(a=>a.available&&a.id!==session.agentId&&[...this.agent.options].some(o=>o.value===a.id));
    this.agent.value=next?.id||session.agentId;
    this.setPlace({id:session.workspaceId,path:session.cwd,name:session.workspaceId.startsWith('task-')?'原任务空间':session.cwd.split(/[\\/]/).pop()||session.cwd});
    this.receipt.replaceChildren(el('span','muted','已带入任务、目录与可用引用。可补充进度再发送，原会话保留。'));
    this.updateSubmit();
  }

  private async inspect(id:string){
    const anchor=await call<Anchor>('context.get',{id});
    const d=dialog('上下文引用');
    const render=(item:Anchor)=>{
      d.body.replaceChildren(el('p','settings-description','版本 '+item.version+(item.hasImage?' · 含局部截图':'')+' · '+item.id));
      if(item.changes)d.body.append(el('p','settings-description','最近更新 · '+Object.keys(item.changes).join('、')));
      describe(d.body,item.target);
    };
    render(anchor);
    d.footer.append(labeledButton('MCP 接入配置',()=>act(async()=>{
      const config=await call<{command:string;args:string[];note:string}>('context.mcp',{id});
      await call('clipboard.write',{text:JSON.stringify({command:config.command,args:config.args},null,2)});
      toast('MCP 配置已复制。'+config.note);
    }),'copy'),labeledButton('撤销引用',()=>act(async()=>{
      if(await confirm('撤销引用','所有共享此引用的会话都将无法再查询它。已发给 Agent 的信息无法撤回。','撤销')){
        await call('context.forget',{id});if(this.attachment?.grant?.id===id){this.attachment=undefined;this.showContext();}d.close();
      }
    }),undefined,'danger'),labeledButton('复制引用 ID',()=>act(()=>call('clipboard.write',{text:id})),'copy'));
    if(['file','cdp'].includes(anchor.target.source))d.footer.append(labeledButton('刷新状态',()=>act(async()=>{
      render(await call<Anchor>('context.refresh',{id}));
    }),'refresh','primary'));
  }

  private renderRows(){
    const q=this.search.value.toLowerCase().trim(),agents=this.actions.agents();
    const sessions=this.actions.sessions().sort((a,b)=>Date.parse(b.startedAt)-Date.parse(a.startedAt));
    const started=this.receipt.querySelector<HTMLElement>('[data-started-session]')?.dataset.startedSession;
    if(started&&!sessions.some(s=>s.id===started))this.receipt.replaceChildren();
    this.count.textContent=String(sessions.length);
    this.history.replaceChildren();
    for(const session of sessions){
      const name=agents.find(a=>a.id===session.agentId)?.name||session.agentId;
      if(q&&![name,session.title,session.cwd].some(value=>value.toLowerCase().includes(q)))continue;
      const status=this.actions.activity(session),row=el('div','task-row');
      const open=button(session.title,()=>act(()=>this.actions.open(session)),undefined,'task-open');
      const meta=el('div','task-meta');
      const place=session.workspaceId.startsWith('task-')?'临时空间':session.cwd.split(/[\\/]/).pop();
      meta.append(el('span','truncate',session.title),el('small','truncate',name+'  ·  '+place));
      open.replaceChildren(this.actions.agentIcon(session.agentId),meta,el('i','status-dot '+status.kind),el('small','',status.label));
      open.title=session.cwd;
      const options=button('会话操作',()=>menu([
        {label:'查看成果',icon:'file',action:()=>reviewTask(session)},
        {label:'交给其他 Agent',icon:'arrow',action:()=>act(()=>this.handoff(session)),disabled:!session.taskPrompt||this.busy},
        {label:'查看对象引用',icon:'pin',action:()=>act(()=>this.inspect(session.anchorId!)),disabled:!session.anchorId},
        {label:'打开工作目录',icon:'folder',action:()=>act(()=>call('path.open',{path:session.cwd}))}
      ],options),'more','icon-button');
      row.append(open,options);this.history.append(row);
    }
    if(!this.history.childElementCount)this.history.append(el('p','task-no-results',q?'没有匹配的会话':'发起任务后，可以在这里继续会话或查看成果。'));
  }
}
