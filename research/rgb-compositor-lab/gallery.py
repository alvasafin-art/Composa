from pathlib import Path
import json
root=Path(__file__).resolve().parent
cases=json.loads((root/"cases.json").read_text(encoding="utf8"))
metrics=json.loads((root/"gallery-metrics.json").read_text(encoding="utf8"))
config=json.loads((root/"evaluation.json").read_text(encoding="utf8"))
moderate=json.loads((root/"moderate.json").read_text(encoding="utf8"))
catalog={}
for case in cases:
    tag=case["Id"]
    s=metrics[tag]
    masks=["auto","click","oracle" if case["Synthetic"] else "box"]
    catalog[tag]=dict(title=config[tag]["title"],modes=masks,regions=[r[0] for r in config[tag]["regions"]],
        aspect=f"{s['native']['Width']} / {s['native']['Height']}",
        metrics={name:{effect:[data["different_pixels"],{k:v["jumps"] for k,v in data["regions"].items()}]
                        for effect,data in meas.items()} for name,meas in s["variants"].items()})
    if tag in moderate:
        item=moderate[tag]
        region=item["region"]
        catalog[tag]["moderateRegion"]=region
        catalog[tag]["moderateVariant"]=item["representative"]
        catalog[tag]["metrics"]["depth16"]["moderate"]=[0,{region:item["base_crop_jumps"]}]
        for name,stats in item["variants"].items():
            catalog[tag]["metrics"][name]["moderate"]=[stats["changed_pixels"],{region:stats["crop_jumps"]}]
template=(root/"gallery-template.html").read_text(encoding="utf8")
(root/"index.html").write_text(template.replace("__CATALOG__",json.dumps(catalog,ensure_ascii=False)),encoding="utf8")
