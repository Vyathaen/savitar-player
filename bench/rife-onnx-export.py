"""Export the pack's RIFE 4.25 (vsrife IFNet, ensemble=False) to ONNX, fixed shape.

Usage: python bench/rife-onnx-export.py <pack-dir> <out.onnx>

Run it with a Python that can import the pack's torch (e.g. a venv whose
sys.path is the pack, or the pack's own interpreter). The wrapper reproduces
what vsrife/__init__.py does before calling the net: pad to a multiple of 64
(2496x1040 -> 2496x1088 here), build tenFlow_div and the backwarp grid, and
encode both frames with Head. The graph it produces needs GridSample, which
ORT 1.32 has no kernel for on CPU or DirectML - see
docs/benchmarks/2026-11-26-framegen-switch-cost.md.
"""
import sys, time
PACK = sys.argv[1] if len(sys.argv) > 1 else r"C:/Users/Vyathaen/Documents/Default Project/SavitarPlayer/dev/packages/compute-pack"
OUT = sys.argv[2] if len(sys.argv) > 2 else rOUT
sys.path.insert(0, PACK)
import torch, torch.nn as nn
import types, importlib.util
pkg = types.ModuleType("vsr"); pkg.__path__ = [PACK + "/vsrife"]; sys.modules["vsr"] = pkg
spec = importlib.util.spec_from_file_location("vsr.IFNet_HDv3_v4_25", PACK + "/vsrife/IFNet_HDv3_v4_25.py")
_mod = importlib.util.module_from_spec(spec); sys.modules[spec.name] = _mod; spec.loader.exec_module(_mod)
IFNet = _mod.IFNet

net = IFNet(scale=1, ensemble=False).eval()
state = torch.load(PACK + "/vsrife/models/flownet_v4.25.pkl", map_location="cpu")
if not isinstance(state, dict):
    state = state.state_dict()
state = { (k[7:] if k.startswith("module.") else k): v for k, v in state.items() }
missing, unexpected = net.load_state_dict(state, strict=False)
missing = [m for m in missing if not m.startswith(("teacher.", "caltime."))]
print("missing", len(missing), "unexpected", len(unexpected))

H, W = 1088, 2496          # 2496x1040 padded to the pack`s modulo 64

class RifeWrap(nn.Module):
    def __init__(self, n):
        super().__init__(); self.net = n
    def forward(self, img0, img1, t):
        ph, pw = img0.shape[2], img0.shape[3]
        flow_div = torch.tensor([(pw - 1.0) / 2.0, (ph - 1.0) / 2.0], dtype=img0.dtype)
        hx = torch.linspace(-1.0, 1.0, pw).view(1, 1, 1, pw).expand(-1, -1, ph, -1)
        vy = torch.linspace(-1.0, 1.0, ph).view(1, 1, ph, 1).expand(-1, -1, -1, pw)
        grid = torch.cat([hx, vy], 1)
        tt = t.expand(1, 1, ph, pw)
        f0 = self.net.encode(img0)
        f1 = self.net.encode(img1)
        return self.net(img0, img1, tt, flow_div, grid, f0, f1)

m = RifeWrap(net).eval()
a = torch.rand(1, 3, H, W); b = torch.rand(1, 3, H, W); t = torch.full((1, 1, 1, 1), 0.5)
torch.set_grad_enabled(False)
with torch.no_grad():
    out = m(a, b, t)
print("torch ok", tuple(out.shape), float(out.mean()))
t0 = time.perf_counter(); torch.onnx.export(m, (a, b, t), OUT, opset_version=17,
    input_names=["img0", "img1", "t"], output_names=["out"], do_constant_folding=True,
    dynamo=False)
print(f"exported in {time.perf_counter()-t0:.1f}s")
