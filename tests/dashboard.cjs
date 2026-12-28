const fs=require('node:fs'),assert=require('node:assert/strict'),vm=require('node:vm');
const script=fs.readFileSync('settings.html','utf8').split('<script>')[1].split('</script>')[0];
const el=()=>({style:{},children:[],replaceChildren(){this.children=[]},append(...items){this.children.push(...items)},appendChild(i){this.children.push(i)},setAttribute(){},addEventListener(k,fn){this[k]=fn}});
const page=el(),elements=new Map(),get=id=>{
 if(id.startsWith('#row'))return get('#ltTasks').children.find(x=>x.id===id.slice(1));
 if(!elements.has(id))elements.set(id,el());return elements.get(id);
};
page.querySelector=get;
const job={Key:'LiftDaily',Id:'daily',State:'Idle',Triggers:[{Type:'DailyTrigger',TimeOfDayTicks:144000000000}]};
let sent,saved;
const ApiClient={
 updatePluginConfiguration:async(id,c)=>saved=c,
 getUrl:x=>x,ajax:async req=>sent=req,
 getPluginConfiguration:async()=>({DownloadTargets:['first'],EnabledCategories:'films',Workers:2,Height:720,AutoTmdb:true}),
 getJSON:async path=>path==='Lift/Downloads/Libraries'?[{Name:'A',Path:'/a',Id:'first'},{Name:'B',Path:'/b',Id:'second'}]:path==='Devices'?{Items:[{Name:'Phone',AppName:'Jellyfin for Android',Id:'p'},{Name:'Browser',AppName:'Jellyfin Web',Id:'b'}]}:path==='ScheduledTasks'?[job]:path==='ScheduledTasks/daily'?job:
 {Today:{Api:3},Day:{Api:8},Preview:{Counts:[68810,2804,16564,807,1573,477,1287],Free:331697242112,EstimateBytes:12690284922,Checked:'2026-12-15T05:54:01Z'},ServerNow:'2026-12-31T14:05:00',Counts:[7450,300,1800,90,170,50,140],Queued:200,Matched:9000,Pending:0,Numbering:1,Missing:2,Errors:0,Issues:[{Title:'Test',Reason:'numbering'}]}
};
vm.runInNewContext(script,{ApiClient,Dashboard:{processPluginConfigurationUpdateResult(){}},document:{createTextNode:s=>s,querySelector:()=>page,createElement:el},setInterval:()=>1,clearInterval(){}});
(async()=>{
 await page.pageshow();await new Promise(r=>setImmediate(r));
 assert.equal(get('#ltTraffic').children[0].children[1].textContent,'3');
 assert.equal(get('#ltTraffic').children[0].children[2].textContent,'8');
 assert.equal(get('#ltTime').value,'04:00');
 assert.match(get('#ltSchedule').textContent,/01\.01\.2027/);
 assert.equal(get('#ltBar').value,98);
 assert.equal(get('#count_series').textContent.replace(/\s/g,''),'1800');
 assert.ok(!script.includes('LiftPilot')&&!script.includes('LiftLoadTest'));
 assert.equal(get('#ltIssues').children.length,1);
 await get('#rowLiftDaily').children[2].onclick();
 assert.equal(sent.url,'ScheduledTasks/Running/daily');
 get('#ltTime').value='06:15';await get('#ltApply').onclick();
 assert.equal(JSON.parse(sent.data)[0].TimeOfDayTicks,225000000000);
 const rows=get('#ltDevices').children;
 assert.equal(rows.length,2);rows[0].children[1].value='480';
 get('#DownloadMode').value='fast';
 get('#VoicePriorities').value='LostFilm, Amedia';
 const targets=get('#downloadTargets').children.map(l=>l.children[0]);
 assert.equal(get('#downloadLink').href,'Lift/Downloads/Page');
 assert.equal(targets.length,2);assert.equal(targets[0].checked,true);assert.equal(targets[1].checked,false);
 targets[0].checked=false;targets[1].checked=true;
 await get('#liftForm').onsubmit({preventDefault(){}});
 assert.equal(saved.DownloadTargets.join(','),'second');
 assert.equal(saved.DeviceLimits.length,1);assert.equal(saved.DeviceLimits[0].DeviceId,'p');assert.equal(saved.DeviceLimits[0].Height,480);
 assert.equal(saved.DownloadMode,'fast');
 assert.equal(saved.VoicePriorities,'LostFilm, Amedia');
 assert.equal(saved.RememberVoice,true);
 console.log('PASS device and audio settings');
 page.pagehide();
 console.log('PASS dashboard totals, categories, alerts, date rollover, launch and schedule');
})();
