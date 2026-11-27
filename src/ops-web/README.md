# ops-web

The operator screens: a React 19 + TypeScript + Vite app (see `docs/DESIGN.md`). In the demo it is not served by Vite but built and hosted by `src/Ops.Console` on port 5181.

```bash
cd src/ops-web
npm ci          # install the locked dependencies (Node ^20.19 or >=22.12)
npm run dev     # Vite dev server on http://localhost:5173
npm run build   # python3 factory3d/build.py (3D scene), tsc -b, vite build into dist/
```

`npm run dev` forwards `/api/oncall` to OnCall (`ONCALL_URL`, default `http://127.0.0.1:5186`) and every other `/api` path to Plant.Api (`PLANT_API_URL`, default `http://127.0.0.1:5180`), so those services must be running (for example with `./demo start`).

`./demo start` builds the screens itself (`factory3d/build.py`, then `vite build --outDir` into the publish folder's `ops-web/`). Ops.Console serves that folder (`OpsConsole:WebDist`, default `ops-web` beside its binaries), answers every client route with `index.html`, and forwards `/api` as described in `docs/configuration.md`.
