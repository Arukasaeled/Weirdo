import {SourceMapConsumer, type RawSourceMap} from 'source-map-js';
import {call} from './bridge';

export interface Target {source:'file'|'uia'|'cdp'|'editor';name?:string;role:string;app?:string;path?:string;url?:string;canPreview?:boolean;range?:{line:number;column:number};sourceMap?:string;generated?:{path:string;line:number;column:number}}

interface SourceMapResult {mapPath:string;map:RawSourceMap}

function localUrl(path:string):URL|null {
  try {
    if(path.startsWith('\\\\'))return new URL(`file:${path.replace(/\\/g,'/').replace(/#/g,'%23').replace(/\?/g,'%3F')}`);
    if(/^[a-zA-Z]:[\\/]/.test(path))return new URL(`file:///${path.replace(/\\/g,'/').replace(/#/g,'%23').replace(/\?/g,'%3F')}`);
    if(/^[a-zA-Z][a-zA-Z\d+.-]*:/.test(path)){
      if(!path.startsWith('file:'))return null;
      return new URL(path);
    }
    if(path.startsWith('//'))return new URL(`file:${path.replace(/#/g,'%23').replace(/\?/g,'%3F')}`);
    return new URL(path.replace(/#/g,'%23').replace(/\?/g,'%3F'),'file:///');
  } catch {
    return null;
  }
}

function localPath(url:URL):string|null {
  if(url.protocol!=='file:'||url.host||url.search||url.hash)return null;
  try {
    const path=decodeURIComponent(url.pathname);
    if(!/^\/[a-zA-Z]:\//.test(path)||/[\x00-\x1f]/.test(path))return null;
    return path.slice(1);
  } catch {
    return null;
  }
}

export async function resolveSourceMap(target:Target):Promise<Target|null> {
  const {path,range}=target;
  if(!path||!range||!Number.isInteger(range.line)||!Number.isInteger(range.column)||range.line<1||range.column<1)return null;
  const response=await call<SourceMapResult|null>('context.sourceMap',{target});
  if(!response)return null;
  const mapUrl=localUrl(response.mapPath);
  if(!mapUrl)return null;
  if(localPath(mapUrl)===null)return null;
  const consumer=new SourceMapConsumer(response.map);
  const generatedColumn=range.column-1;
  const original=consumer.originalPositionFor({line:range.line,column:generatedColumn});
  if(!original.source||!Number.isInteger(original.line)||!Number.isInteger(original.column)||original.line<1||original.column<0)return null;
  let exact=false;
  consumer.eachMapping(mapping=>{
    if(mapping.generatedLine===range.line&&mapping.generatedColumn===generatedColumn&&mapping.source===original.source&&mapping.originalLine===original.line&&mapping.originalColumn===original.column)exact=true;
  });
  if(!exact)return null;
  const source=original.source;
  let originalUrl:URL|null;
  try {
    originalUrl=/^[a-zA-Z]:[\\/]/.test(source)||source.startsWith('\\\\')?localUrl(source):new URL(source,mapUrl);
  } catch {
    return null;
  }
  const originalPath=originalUrl&&localPath(originalUrl);
  if(originalPath===null)return null;
  return {...target,source:'editor',path:originalPath,range:{line:original.line,column:original.column+1},sourceMap:response.mapPath,generated:{path,line:range.line,column:range.column}};
}
