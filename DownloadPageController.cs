using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Cryptography;

namespace Lift;

// Jellyfin Web reserves its dashboard router for administrators. Only the empty
// page is public. The browser authenticates with Jellyfin itself, on this origin.
[ApiController]
public sealed class DownloadPageController : ControllerBase
{
    [HttpGet("Lift/Downloads/Page"), AllowAnonymous]
    public IActionResult PageShell()
    {
        using var stream=typeof(Plugin).Assembly.GetManifestResourceStream("Lift.downloads.html")!;
        using var reader=new StreamReader(stream);
        var html=reader.ReadToEnd();
        var nonce=Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        Response.Headers.CacheControl="no-store";
        Response.Headers["Referrer-Policy"]="no-referrer";
        Response.Headers["Content-Security-Policy"]=$"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'unsafe-inline'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
        var shell="""
<meta name="viewport" content="width=device-width,initial-scale=1">
<style>
:root{color-scheme:dark;font:16px/1.5 system-ui;background:#10161e;color:#eff5fa}
body{max-width:850px;margin:auto;padding:1rem}
form,#session{background:#1d2732;padding:1.2rem;border-radius:1rem;margin:1rem 0}
#auth{max-width:24rem;margin:8vh auto}
label{display:block;margin-top:.7rem}input,select,button{font:inherit;color:inherit;background:#111923;border:1px solid #526173;border-radius:.55rem;padding:.65rem;box-sizing:border-box}
input,select{display:block;width:100%;margin:.3rem 0 1rem}
button{background:#117a9c;cursor:pointer}button:disabled{opacity:.5;cursor:default}
#session button{float:right;padding:.15rem .8rem}#error{color:#ffd190}
[hidden]{display:none!important}#session{overflow:auto}p{overflow-wrap:anywhere}
</style>
<form id="auth"><h2>Загрузки Lift</h2><p>Войдите с учётной записью Jellyfin этого сервера.</p>
<label>Пользователь<input id="username" autocomplete="username" required></label>
<label>Пароль<input type="password" autocomplete="current-password" id="password"></label>
<button id="enter">Войти</button><p id="error" role="status"></p></form>
<div id="session" hidden><button id="logout">Выйти</button><span id="who"></span></div>
<script>
const sessionBox=document.getElementById('session'),authBox=document.getElementById('auth');
const base=new URL('../../',location.href);
const header='MediaBrowser Client="Lift Downloads", Device="Browser", DeviceId="Lift-'+crypto.getRandomValues(new Uint32Array(4)).join('-')+'", Version="1"';
let token='';
async function call(url,method='GET',data){
 const u=new URL(url,base);
 if(u.origin!==location.origin)throw Error();
 const response=await fetch(u,{method,redirect:'error',cache:'no-store',credentials:'omit',body:data,
  headers:{Authorization:header+(token?', Token="'+token+'"':''),'Content-Type':'application/json'}});
 if(response.status===401 && token){token='';location.reload();}
 if(!response.ok)throw Error();
 return response.headers.get('content-type')?.includes('json')?response.json():null;
}
const ApiClient={getUrl:p=>new URL(p,base).href,getJSON:p=>call(p),ajax:r=>call(r.url,r.type,r.data)};
function logout(){
 if(!token)return;
 fetch(new URL('Sessions/Logout',base),{method:'POST',credentials:'omit',redirect:'error',keepalive:true,
 headers:{Authorization:header+', Token="'+token+'"'}}).catch(()=>{});
 token='';
}
window.addEventListener('pagehide',logout);
window.addEventListener('pageshow',e=>{if(e.persisted)location.reload()});
document.getElementById('logout').onclick=()=>{logout();location.reload()};
authBox.onsubmit=async e=>{
 e.preventDefault();
 const pass=document.getElementById('password'),btn=document.getElementById('enter');
 btn.disabled=true;
 try{
  const body=JSON.stringify({Username:document.getElementById('username').value,Pw:pass.value});
  pass.value='';
  const auth=await call('Users/AuthenticateByName','POST',body);
  token=auth.AccessToken;
  if(!token)throw Error();
  await call('Lift/Downloads');
  document.getElementById('who').textContent=auth.User.Name;
  authBox.hidden=true;sessionBox.hidden=false;
  const page=document.querySelector('.pluginConfigurationPage');
  page.hidden=false;page.dispatchEvent(new Event('pageshow'));
 }catch{
  logout();
  document.getElementById('error').textContent='Вход не выполнен. Проверьте учётные данные, разрешения на скачивание и доступ к серверу.';
 }finally{btn.disabled=false}
};
if(!window.isSecureContext){
 for(const field of authBox.elements)field.disabled=true;
 document.getElementById('error').textContent='Для входа откройте страницу по HTTPS или на localhost.';
 authBox.onsubmit=e=>e.preventDefault();
}
</script>
""";
        return Content(html.Replace("<body>","<body>"+shell)
            .Replace("data-role=\"page\"","hidden data-role=\"page\"")
            .Replace("<script>",$"<script nonce=\"{nonce}\">"),"text/html; charset=utf-8");
    }
}