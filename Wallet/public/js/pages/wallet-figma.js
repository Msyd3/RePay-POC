"use strict";
(() => {
  const q=(r,n)=>r.querySelector('[data-name="'+n+'"]');
  const qa=(r,n)=>[...r.querySelectorAll('[data-name="'+n+'"]')];
  const mobile=()=>!matchMedia("(min-width:600px)").matches;
  function frame(lang,index,forceMobile=mobile()) {
    const key=(lang==="ar"?"ar":"en")+(forceMobile?"m":"d")+"-"+index;
    const markup=window.RePayDesign?.[key]; if(!markup)return null;
    const f=new DOMParser().parseFromString(markup,"text/html").body.firstElementChild;
    for(const n of f.querySelectorAll("[style]")){n.removeAttribute("style");n.classList.add("fig-sar-font")}
    f.classList.add("fig-page",forceMobile?"fig-mobile":"fig-desktop");f.dataset.screen=index;f.dir="ltr";
    // Figma status bar is presentation-only; keep its layout space, remove simulated time.
    if(forceMobile)for(const p of f.querySelectorAll("p"))if(p.textContent.trim()==="9:41"){p.parentElement.remove()}
    // Explicitly normalize background and dialog positions to viewport.
    if([5,6,7,10,11,12,13].includes(index)){
      const ch=[...f.children];const panel=ch.at(-1),scrim=ch.at(-2);
      panel.classList.add("fig-dialog");scrim.classList.add("fig-scrim");
    }

    f.dataset.locale=lang;
    // Figma exported text boxes were sized to the font bounds; HTML needs
    // room for glyph overhang and dynamic text.
    for(const name of ["Name","Email","Phone","Cards","Transactions","Language","Privacy policy","Terms & conditions"]){
      for(const n of qa(f,name)){
        n.classList.add("fig-profile-row");
        for(const p of n.querySelectorAll("p"))p.textContent=p.textContent.replace(/[‹›\u200e\u200f]/g,"").trim();
      }
    }
    if(index===0||index===1){
      f.classList.add("fig-auth");for(const n of qa(f,"Upper flexible space"))n.remove();
      const content=q(f,"Content")||f;
      for(const child of [...content.children])if(child.classList.contains("flex-[1_0_0]"))child.remove();
      const heading=q(f,"Heading");if(index===0&&heading)heading.querySelector("p").textContent=lang==="ar"?"التسجيل":"Sign up";
      const phone=q(f,"Mobile number");if(phone){
        const parts=phone.querySelectorAll("p");if(parts.length>1){parts[0].remove();parts[1].textContent="05X XXX XXXX";}
      }
    }
    // The 72px badge is centered within its icon container.
    return f;
  }
  function bind(target,source,after){
    if(!target||!source)return;
    target.setAttribute("role","button");if(!target.textContent.trim())target.setAttribute("aria-label",source.getAttribute("aria-label")||source.textContent.trim()||target.dataset.name||"");target.tabIndex=source.disabled?-1:0;
    if(source.disabled)target.setAttribute("aria-disabled","true");
    target.addEventListener("click",e=>{e.preventDefault();e.stopPropagation();if(!source.disabled){source.click();after?.()}});
    target.addEventListener("keydown",e=>{if(e.key==="Enter"||e.key===" "){e.preventDefault();target.click()}});
  }
  function replaceInput(p,source,opts={}){
    if(!p||!source)return;
    const i=document.createElement("input");i.className="fig-input";i.type=source.type;i.inputMode=source.inputMode;if(source.maxLength>=0)i.maxLength=source.maxLength;i.readOnly=source.readOnly;i.autocomplete=source.autocomplete;i.dir=opts.dir||source.dir||"auto";i.setAttribute("aria-label",opts.label||source.getAttribute("aria-label")||source.closest("label")?.textContent||"");
    i.placeholder=opts.placeholder??p.textContent.trim();i.value=source.value;if(opts.align)i.classList.add(opts.align==="right"?"fig-input-right":"fig-input-left");
    i.addEventListener("input",()=>{source.value=i.value;source.dispatchEvent(new Event("input",{bubbles:true}))});
    const parent=p.parentElement;parent.classList.add("fig-control-slot");p.classList.add("fig-text");p.replaceChildren(i);p.classList.add("w-full");return i;
  }
  function profileData(f,old,lang,preview){
    const rows=[...old.querySelectorAll(".row")];const keys=["Name","Email","Phone","Cards","Transactions","Language","Privacy policy","Terms & conditions"];
    keys.forEach((key,i)=>{
      const node=q(f,key),row=rows[i]; if(!node||!row)return;
      if(i!==2)bind(node,row);else node.classList.add("fig-phone-row");
      if([0,1,2].includes(i)){
        const value=row.querySelector(".value span")?.textContent||"—";
        const ps=[...node.querySelectorAll("p")];const out=lang==="ar"?ps[0]:ps.at(-1);if(!out)return;
        out.textContent=value;
        out.classList.add("fig-text","fig-profile-value");
      }
    });
    const identity=q(f,"Identity");bind(identity,old.querySelector(".identity"));
    const chosen=old.querySelector(".identity img");if(chosen&&identity){const m=chosen.getAttribute("src")?.match(/remoji-(\d{2})/);const id=m?Number(m[1])-1:-1;
      const picker=frame("en",5,false),opts=picker?qa(picker,"Avatar option"):[];if(opts[id]){const a=opts[id].cloneNode(true);a.classList.add("fig-selected-avatar");identity.replaceChildren(a)}else identity.replaceChildren(chosen.cloneNode(true));}
    bind(q(f,"Sign out"),old.querySelector(".actions .pill"));
    bind(q(f,"Delete account"),old.querySelector(".text-danger"));
  }
  function extra(f,old,preview,screen,lang){
    const extras=[...old.querySelectorAll(".notice,.link-button")];
    if(preview){const badge=document.createElement("div");badge.className="fig-preview-label";badge.dir=lang==="ar"?"rtl":"ltr";badge.textContent=lang==="ar"?"معاينة تجريبية — لا توجد مدفوعات حقيقية":"Demo — no real payments";f.append(badge)}
    if(!extras.length)return;
    const area=document.createElement("div");area.className="fig-side-actions";area.dir=lang==="ar"?"rtl":"ltr";
    extras.forEach(x=>{if(x.classList.contains("notice")&&preview) return;area.append(x)});
    if(area.childNodes.length)(f.classList.contains("fig-auth")||screen===2||screen===8?(q(f,"Content")||f):f).append(area);
  }
  function project(root,screen,lang,preview,approved){
    const index={login:0,otp:1,"add-card":2,approval:3,profile:4,cards:8,transactions:9}[screen];
    // Unverified wallet services and legacy transfers keep their existing safe state screens.
    const canProject=preview||screen==="login"||screen==="otp"||screen==="profile"&&!!root.querySelector(".actions .text-danger")||screen==="cards"&&!!root.querySelector(".card-record")||screen==="add-card"&&!!root.querySelector(".test-card-picker");
    if(!canProject||screen==="approval"&&approved){root.classList.remove("fig-shell");return}
    const f=frame(lang,index);if(!f)return;
    const old=document.createElement("div");old.append(...root.childNodes);
    root.classList.add("fig-shell");
    if([1,2,3,8,9].includes(index)){
      const bar=old.querySelector(".nav"), existing=q(f,"‹ Back");
      if(bar){bar.classList.add("fig-nav-fixed");if(index===1){bar.classList.add("fig-auth-back");f.append(bar);}bar.dir="ltr";if(existing)existing.replaceWith(bar);else if(index!==1)(q(f,"Content")||f).prepend(bar)}
    }
    if(index===4)profileData(f,old,lang,preview);
    if(index===0){
      const phone=q(f,"Mobile number"),p=phone?.querySelector("p:last-child");
      const input=replaceInput(p,old.querySelector("input"),{dir:"ltr",placeholder:"05X XXX XXXX",align:"left"});if(input){input.parentElement.classList.add("fig-phone-entry");input.setAttribute("aria-label",lang==="ar"?"رقم الجوال":"Mobile number")}
      const next=preview?old.querySelector(".link-button"):old.querySelector(".pill.primary");bind(q(f,"Continue"),next);if(preview)next?.remove();
    }
    if(index===1){
      const group=q(f,"Six digit code"),src=old.querySelector("input");const boxes=[...(group?.children||[])],inputs=[];
      boxes.forEach((b,i)=>{const p=b.querySelector("p")||b;const inp=document.createElement("input");inp.className="fig-otp";inp.setAttribute("aria-label",(lang==="ar"?"رقم ":"Digit ")+(i+1));inp.inputMode="numeric";inp.maxLength=1;inp.autocomplete=i===0?"one-time-code":"off";inp.readOnly=src.readOnly;inp.placeholder=p.textContent.trim();inp.value=src.readOnly?"":src.value[i]||"";p.replaceChildren(inp);if(p!==b)p.classList.add("w-full","h-full");inputs.push(inp);inp.addEventListener("input",()=>{inp.value=inp.value.replace(/[^0-9٠-٩]/g,"").slice(-1);src.value=inputs.map(a=>a.value).join("");if(inp.value)inputs[i+1]?.focus()});inp.addEventListener("keydown",e=>{if(e.key==="Backspace"&&!inp.value)inputs[i-1]?.focus()});inp.addEventListener("paste",e=>{e.preventDefault();const value=e.clipboardData.getData("text").replace(/\D/g,"").slice(0,6);inputs.forEach((a,j)=>a.value=value[j]||"");src.value=value})});
      bind(q(f,"Verify"),old.querySelector(".pill.primary"));const resend=old.querySelector(".link-button");bind(q(f,"Resend"),resend);resend?.remove();{const desc=q(f,"Heading")?.querySelector("p:last-child"),message=old.querySelector(".auth-heading .muted");if(desc&&message)desc.textContent=message.textContent;const r=q(f,"Resend")?.querySelector("p");if(r&&resend)r.textContent=resend.textContent;}
    }
    if(index===2){
      const src=[...old.querySelectorAll("input")];["Cardholder name","Card number","Expiry date","CVV"].forEach((n,i)=>{const node=q(f,n);if(node)replaceInput([...node.querySelectorAll("p")].at(-1),src[i],{dir:i?"ltr":"auto",align:lang==="ar"?"right":"left"})});
      const save=q(f,"Save card"),picker=old.querySelector(".test-card-picker");
      const safety=[...f.querySelectorAll("p")].find(p=>/بطاقتك محمية|Your card is protected|Your card is secure/i.test(p.textContent));if(safety)safety.textContent=lang==="ar"?"لا تدخل بيانات بطاقة حقيقية. هذه تجربة فقط.":"Do not enter real card details. Test only.";
      if(save&&picker){save.parentElement.insertBefore(picker,save);const p=save.querySelector("p");if(p)p.textContent=lang==="ar"?"حفظ البطاقة التجريبية":"Save test card"}
      bind(save,old.querySelector(".pill.primary"));
    }
    if(index===3){bind(q(f,"Approve"),old.querySelector(".approval-actions .primary"));bind(q(f,"Deny"),old.querySelector(".approval-actions button"))}
    if(index===8){
      const list=q(f,"Cards list");if(list){list.classList.add("fig-card-list");list.replaceChildren(...old.querySelectorAll(".card-record,.empty"));}
    }
    if(index===9){for(const x of qa(f,"Agent transaction")){x.removeAttribute("role");x.removeAttribute("tabindex");x.classList.add("fig-readonly-transaction");const a=q(x,"Amount · SAR symbol");if(a)a.classList.add("fig-debit")}}
    extra(f,old,preview,index,lang);
    root.replaceChildren(f);
  }
  function projectSheet(root,overlay,panel,lang,index){
    const f=frame(lang,index);if(!f)return null;
    const shade=f.querySelector(".fig-scrim"),dialog=f.querySelector(".fig-dialog");if(!shade||!dialog)return null;
    const oldButtons=[...panel.querySelectorAll("button")],primary=panel.querySelector(".primary"),cancel=oldButtons.at(-1);
    if([6,7].includes(index)){
      const inp=q(dialog,"Input");replaceInput(inp?.querySelector("p"),panel.querySelector("input"));bind(q(dialog,index===6?"Save":"Continue"),primary);bind(q(dialog,"Cancel"),cancel);
    }else if([10,11,12].includes(index)){
      bind(q(dialog,index===10?"Sign out":index===11?"Continue to delete":"Delete card"),oldButtons[0]);bind(q(dialog,"Cancel"),cancel);
    }else if(index===13){
      const choices=[["English","en"],["العربية","ar"]].map(([name,code])=>({node:q(dialog,name),code,source:panel.querySelector('[data-code="'+code+'"]')}));
      function indicate(selected){
        for(const {node,code} of choices){if(!node)continue;const label=[...node.querySelectorAll("p")].find(p=>p.className.includes("text-[14px]"));if(label){label.textContent=code===selected?"✓":"";label.classList.add("fig-language-check");label.setAttribute("aria-hidden","true")}node.setAttribute("aria-pressed",String(code===selected));}
      }
      indicate(lang);
      for(const {node,code,source} of choices)bind(node,source,()=>indicate(code));
      bind(q(dialog,"Done"),primary);
    }else if(index===5){
      const done=q(dialog,"Done")||[...dialog.children].at(-1);const opts=qa(dialog,"Avatar option");const order=lang==="ar"?[4,3,2,1,0,9,8,7,6,5]:[0,1,2,3,4,5,6,7,8,9];const originals=[...panel.querySelectorAll(".avatar-option")];
      if(opts.length===originals.length){opts.forEach((n,i)=>bind(n,originals[order[i]],()=>{opts.forEach(x=>x.classList.toggle("fig-active-avatar",x===n))}))}
      else if(mobile()){
        // The mobile Figma file positions its ten original shapes absolutely; create accessible hit targets over them.
        const ys=[86,170],xs=[30,102,174,246,318];
        ys.forEach((y,j)=>xs.forEach((x,k)=>{const n=document.createElement("button");n.type="button";n.className="fig-avatar-hit";n.dataset.avatar=(j*5+k+1);n.setAttribute("aria-label",(lang==="ar"?"الصورة ":"Avatar ")+(j*5+k+1));n.classList.add("fig-hit-"+(j*5+k));bind(n,originals[order[j*5+k]],()=>{dialog.querySelectorAll(".fig-avatar-hit").forEach(a=>a.classList.toggle("fig-active-avatar",a===n))});dialog.append(n)}))
      }
      bind(done,primary);
    }
    shade.addEventListener("click",()=>overlay.querySelector(".overlay")?.click());
    const wrap=document.createElement("div");wrap.className="fig-page "+(mobile()?"fig-mobile":"fig-desktop")+" fig-modal-wrap";wrap.append(shade,dialog);
    dialog.setAttribute("role","dialog");dialog.setAttribute("aria-modal","true");dialog.setAttribute("aria-label",panel.getAttribute("aria-label")||"");
    overlay.append(wrap);return dialog;
  }
  window.RePayPixel={frame,project,projectSheet};
})();
