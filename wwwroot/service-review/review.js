'use strict';
const $=id=>document.getElementById(id);
const put=(id,value)=>{$(id).textContent=value};
const expire=()=>{$('loading').hidden=true;$('review').hidden=true;$('expired').hidden=false;$('continue').removeAttribute('href')};
const token=location.hash.slice(1);
// The fragment is not sent to the server; keeping it allows a page refresh.
(async()=>{
  if(!/^[0-9a-f]{64}$/.test(token)){expire();return}
  try {
    const response=await fetch('/api/service-reviews/lookup',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({token}),cache:'no-store',credentials:'omit',referrerPolicy:'no-referrer'});
    if(!response.ok){expire();return}
    const r=await response.json();
    let provider;
    try{provider=new URL(r.providerUrl)}catch{expire();return}
    if(provider.protocol!=='https:'||provider.username||provider.password||provider.hostname!==r.providerDomain||r.status!=='review_only'||r.executionAllowed!==false){expire();return}
    const remaining=Date.parse(r.expiresAt)-Date.now();
    if(!Number.isFinite(remaining)||remaining<=0){expire();return}
    const en=r.language==='en';
    document.documentElement.lang=en?'en':'ar';document.documentElement.dir=en?'ltr':'rtl';
    document.title=en?'RePay | Review your option':'RePay | مراجعة الخيار';
    put('status',en?'Ready to review':'جاهز للمراجعة');
    put('heading',en?'Review your option':'راجع خيارك');
    put('intro',en?'Check your choice before continuing.':'تأكد من اختيارك قبل المتابعة.');
    put('kind',r.kind==='booking'?(en?'Booking':'حجز'):(en?'Order':'طلب'));
    put('title',r.title);
    if(r.displayedFare){put('fare-label',en?'Fare shown in search':'السعر المعروض في البحث');put('fare',r.displayedFare);$('fare-block').hidden=false}
    if(r.details){put('details',r.details);$('details').hidden=false}
    put('provider-label',en?'Provider website':'موقع الجهة');
    put('provider',r.providerDomain);
    put('notice',en?'Nothing has been booked, ordered or paid. Check the current price, availability and terms with the provider.':'لم يتم الحجز أو الطلب أو الدفع. راجع السعر النهائي والتوفر والشروط لدى الجهة.');
    put('continue',en?'Continue to provider':'المتابعة إلى موقع الجهة');
    $('continue').href=provider.href;
    put('caption',en?'This link is valid for up to five minutes.':'رابط المراجعة صالح لمدة تصل إلى خمس دقائق.');
    if(en){$('expired').querySelector('h1').textContent='Review unavailable';$('expired').querySelector('p').textContent='Return to your conversation and ask for a new review.'}
    $('loading').hidden=true;$('review').hidden=false;
    setTimeout(expire,Math.min(remaining,300000));
  } catch {expire()}
})();
