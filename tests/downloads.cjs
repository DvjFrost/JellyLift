const fs=require('node:fs'),assert=require('node:assert/strict'),vm=require('node:vm');
const script=fs.readFileSync('downloads.html','utf8').split('<script>')[1].split('</script>')[0];
const elements=new Map();
const node=()=>({children:[],append(...items){this.children.push(...items)},appendChild(v){if(!this.children.length)this.value=v.value;this.children.push(v)},
 set textContent(s){this.label=s;this.children=[];this.value=''},selectedIndex:0,addEventListener(){}});
const get=id=>{if(!elements.has(id))elements.set(id,node());return elements.get(id)};
let request,removed;
const ApiClient={
 getUrl:x=>x,ajax:async r=>{if(r.type==="DELETE")removed=r.url;else request=JSON.parse(r.data)},
 getJSON:async url=>{
  if(url.includes('Search'))return [{Id:400,Name:'Dexter (2006) [Lift-400]',Series:true}];
  if(url.includes('Libraries'))return [{Series:false,Id:'movie'},{Series:true,Id:'tv'}];
  if(url.includes('Episodes'))return ['S02E01','S01E02-E03','S01E04'];
  if(url.includes('Options')){
   assert.match(url,/season=(1&episode=2-3|2&episode=1)&codec=h264/);
   return {Heights:[1080,720,360],Audio:['Fox','Fox']};
  }
  return removed?[]:[{Id:"job",Name:"Dexter (2006) [Lift-400] · S02E01",State:"Готово",Codec:"h264",CanCancel:false}];
 }
};
vm.runInNewContext(script,{document:{createElement:node,querySelector:()=>({querySelector:s=>get(s.slice(3)),addEventListener(){}})},
 ApiClient,Option:class{constructor(text,value){this.text=text;this.value=value}}});
(async()=>{
 get('Query').value='Dexter';get('Codec').value='h264';
 const event={preventDefault(){}};
 await get('Search').onsubmit(event);
 assert.equal(get('Add').disabled,false);
 assert.equal(get('Dest').value,'tv');
 assert.equal(get('Height').value,720);
 get('Voice').value='1';
 await get('Pick').onsubmit(event);
 assert.deepEqual(request,{Id:400,Season:1,Episode:'2-3',Codec:'h264',Height:720,Audio:1,Voice:'Fox',Destination:'tv'});
 get('Season').value='-1';await get('Season').onchange();
 assert.equal(get('Episode').disabled,true);
 await get('Pick').onsubmit(event);
 assert.equal(request.Season,-1);assert.equal(request.Episode,'*');
 get('Season').value='2';await get('Season').onchange();
 assert.equal(get('Episode').disabled,false);assert.equal(get('Episode').children.length,2);
 await get('Pick').onsubmit(event);
 assert.equal(request.Season,2);assert.equal(request.Episode,'*');
 assert.equal(get('Clear').disabled,false);
 await get('Clear').onclick();assert.equal(removed,'Lift/Downloads/history');
 assert.equal(get('Clear').disabled,true);
 removed=null;await get('Pick').onsubmit(event);
 assert.equal(get('Title').children[0].text,'Dexter (2006)');
 assert.equal(get('Title').children[0].value,400);
 assert.equal(get('Jobs').children[0].children[0].label,'Dexter (2006) · S02E01');
 const button=get('Jobs').children[0].children[1];
 await button.onclick();
 assert.equal(removed,'Lift/Downloads/history/job');
 assert.equal(get('Jobs').children.length,0);
 console.log('PASS history removal without file deletion');
 console.log('PASS downloads search, library filtering, episode range, voice index and default quality');
})().catch(e=>{console.error(e);process.exitCode=1});
