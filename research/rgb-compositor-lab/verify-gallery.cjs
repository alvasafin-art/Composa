const fs = require("fs"), path = require("path"), vm = require("vm");
const root=__dirname;
const html=fs.readFileSync(path.join(root,"index.html"),"utf8");
const script=html.match(/<script>([\s\S]*?)<\/script>/)[1];
const nodes=new Map();
function element() {
  const control={children:[],dataset:{},value:"",append(x){this.children.push(x);},
    setAttribute(){},replaceChildren(...children){this.children=children;}};
  return control;
}
function get(id) { if(!nodes.has(id)) nodes.set(id,element()); return nodes.get(id); }
get("effect").value="fog";get("mode").value="auto";get("gate").value="guard";get("zoom").value="200";
const context={document:{getElementById:get,createElement:element,documentElement:{style:{setProperty(){}}}},console};
vm.runInNewContext(script+"\n globalThis.data=catalog;",context);
const png=new Set();
let states=0;
for (const [name,entry] of Object.entries(context.data)) {
  const item=get("scenes").children.find(x=>x.dataset.key===name);
  item.onclick();
  for (const mode of entry.modes) for (const type of (entry.moderateRegion?["fog","moderate","range"]:["fog","range"]))
  for (const gate of ["raw","guard","optical"])
  for (const zone of (type==="moderate"?[entry.moderateRegion]:gate==="raw"?entry.regions.slice(0,1):entry.regions))
  for (const zoom of ["100","200"]) {
    for (const [id,value] of Object.entries({effect:type,mode,gate,zone,zoom})) get(id).value=value;
    context.render(false);
    for (const [id,value] of Object.entries({effect:type,mode,gate,zone,zoom})) get(id).value=value;
    context.render(false);
    const rootUrl="results/"+name+"/", variant="rgb-"+mode+"-"+gate;
    if(get("base").src!==rootUrl+"depth16-"+type+".png" ||
       get("candidate").src!==rootUrl+variant+"-"+type+".png" ||
       get("crop").src!=="gallery/"+name+"-"+type+"-"+zone+"-"+variant+"-"+zoom+".png")
      throw Error("Incorrect gallery selection "+[name,type,mode,gate,zone,zoom].join("/"));
    for (const id of ["orig","base","candidate","crop"]) png.add(get(id).src);
    for (const id of ["mask-link","continued-link","influence-link","all-masks-link"]) png.add(get(id).href);
    states++;
  }
}
for(const f of png) if(!fs.existsSync(path.join(root,f))) throw Error("Missing gallery resource "+f);
console.log(JSON.stringify({scenes:Object.keys(context.data).length,states,assets:png.size}));
