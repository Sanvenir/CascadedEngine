using System;
using Cascaded.RuntimeUI;
using Scripting.Generated.Bindings;
using Scripting.Generated.Graph;
using Scripting.Managed;

namespace Cascaded.Tests.RuntimeUiGpuFixture;

public sealed class RuntimeUiGpuFixtureScript : IGameScript, IProjectRendering
{
    public void RegisterPipelines(RenderPipelines pipelines)
    {
        pipelines.RegisterGraph(ViewportPurpose.Game, () => new FixturePipeline());
    }

    public void OnEngineReady() { }
    public void OnStart() { }
    public void OnUpdate(GameUpdateContext update) { }

    private sealed class FixturePipeline : IViewportPipeline
    {
        private RuntimeUiContext ui;
        private RuntimeUiDataModel model;
        private readonly RuntimeUiGpuRenderer renderer = new();
        private int renderCount;
        private object deviceKey;
        private long generation;

        private void EnsureUi(uint w, uint h)
        {
            if (ui != null)
            {
                ui.SetViewport((int)w, (int)h, 1.0f);
                return;
            }
            ui = new RuntimeUiContext("gpu_fixture", string.Empty, (int)w, (int)h, 1.0f);
            ui.TryLoadDefaultSystemFonts();
            model = ui.CreateDataModel("fx")
                .BindBool("clicked", false)
                .BindBool("shifted", false)
                .BindAction("toggle", _ => model.SetBool("clicked", !model.GetBool("clicked")))
                .Seal();

            string rml = """
                <rml>
                <head>
                <style>
                  body, div, button { display: block; }
                  body { margin: 0; padding: 0; width: 100%; height: 100%; pointer-events: none; font-family: sans-serif; font-size: 16px; color: #ffffff; }
                  #tl-red { position: absolute; left: 10px; top: 10px; width: 60px; height: 60px; background-color: #ff0000; }
                  #br-blue { position: absolute; left: 250px; top: 170px; width: 60px; height: 60px; background-color: #0000ff; }
                  #alpha-white { position: absolute; left: 100px; top: 10px; width: 60px; height: 60px; background-color: rgba(255, 255, 255, 128); }
                  #clip-box { position: absolute; left: 10px; top: 100px; width: 60px; height: 60px; overflow: hidden; }
                  #clip-inner { width: 120px; height: 120px; background-color: #ffff00; }
                  #after-clip-magenta { position: absolute; left: 200px; top: 100px; width: 40px; height: 40px; background-color: #ff00ff; }
                  #toggle-btn { position: absolute; left: 125px; top: 100px; width: 40px; height: 40px; background-color: #00ffff; pointer-events: auto; }
                  #toggle-btn.on { background-color: #ff8800; }
                  #toggle-btn.shifted { left: 255px; }
                  #cjk-label { position: absolute; left: 10px; top: 185px; width: 140px; height: 32px; color: #ffffff; font-size: 18px; }
                </style>
                </head>
                <body data-model="fx">
                  <div id="tl-red"></div>
                  <div id="br-blue"></div>
                  <div id="alpha-white"></div>
                  <div id="clip-box"><div id="clip-inner"></div></div>
                  <div id="after-clip-magenta"></div>
                  <button id="toggle-btn" data-class-on="clicked" data-class-shifted="shifted" data-event-click="toggle('btn')"></button>
                  <div id="cjk-label">中文UI</div>
                </body>
                </rml>
                """;
            ui.LoadDocumentFromMemory(rml, showImmediately: true);
        }

        public bool Render(ViewportFrame frame)
        {
            EnsureUi(frame.Width, frame.Height);
            ++renderCount;
            if (renderCount == 1)
            {
                deviceKey = frame.DeviceIdentity;
                generation = frame.ShaderGeneration;
            }
            if (deviceKey == null || !ReferenceEquals(frame.DeviceIdentity, deviceKey) ||
                generation != frame.ShaderGeneration)
                throw new InvalidOperationException("Cache identity changed without a reload");

            if (renderCount == 2)
            {
                // Simulate real mouse click on #toggle-btn center (145, 120)
                ui.SendMouseMove(145, 120);
                ui.SendMouseButton(0, true);
                ui.SendMouseButton(0, false);
            }
            if (renderCount == 3) model.SetBool("clicked", false);
            if (renderCount == 4) renderer.ResetSessionCache();
            if (renderCount == 5) model.SetBool("clicked", true);
            if (renderCount == 6) model.SetBool("shifted", false);
            ui.Update(0.016);

            // Clear background to pure dark green (0, 166, 0, 255)
            var clear = AttachmentConfig.Clear(GraphicsClearValue.ClearColor(0.0f, 0.65f, 0.0f, 1.0f));
            frame.Graph.Rast(RenderPass.New(frame.Color, clear));

            if (!renderer.RenderOverlay(frame, ui)) return false;
            if (renderCount == 4 && (renderer.CachedGeometryCount == 0 || renderer.CachedTextureCount == 0))
                throw new InvalidOperationException("Renderer reset did not restore retained geometry and glyphs");
            if (renderCount != 5) return true;

            // Two overlays in the same unsubmitted graph. The orange button in
            // the first pass must survive a changed uniform and mesh in the next.
            model.SetBool("clicked", false);
            model.SetBool("shifted", true);
            ui.Update(0);
            return renderer.RenderOverlay(frame, ui);
        }

        public void Dispose()
        {
            renderer.Dispose();
            ui?.Dispose();
            ui = null;
        }
    }
}
