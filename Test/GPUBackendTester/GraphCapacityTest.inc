namespace graph_fixture
{
    void CheckLateHandleFailure(TestContext& ctx, GPUGraph& graph)
    {
        auto texture = CreateCaptureRT(ctx, size, size).GetExternalManagedTexture();
        auto refs = texture.use_count();
        auto token = graphics_backend__GPUGraph_registerStrongHandle(&graph, texture, "graphics_backend::GPUTexture");
        Require(token && texture.use_count() == refs + 1, "failed to register test attachment");
        auto stages = graph.GetGraphStages();
        auto indices = graph.GetPassIndices();
        auto count = graph.GetRenderPasses().size();
        // A live external target and a complete first draw precede a null external
        // vertex-buffer token. A malformed wire prefix would report 1010 instead.
        constexpr uint32_t append = 360413930u, create = 3430595283u;
        constexpr uint32_t draw = 3022190286u, bind = 49540544u;
        uint32_t block[]{
            0x32525047u, 3520593689u, 104u,
            374812188u, 1u, uint32_t(token), uint32_t(token >> 32), 0u,
            1482369461u, 76u, 2954184050u,
            append, 24u, create, draw, 3u, 1u, 0u, 0u,
            append, 32u, create, bind, 4u, 0x74736574u, 1u, 0u, 0u, 0u
        };
        graphics_backend__GPUGraph__Rast(&graph, reinterpret_cast<uint8_t const*>(block), sizeof(block));
        auto error = graphics_backend__GPUGraph__LastErrorCode(&graph);
        graphics_backend__GPUGraph__ReleaseHandle(&graph, token);
        Require(error == graphics_backend__GPUGraph_ERROR_BAD_OBJECT_HANDLE &&
            graph.GetGraphStages() == stages && graph.GetPassIndices() == indices &&
            graph.GetRenderPasses().size() == count && texture.use_count() == refs,
            "late handle failure changed the graph or retained an uncommitted attachment");
    }

    void CheckReplayLayouts()
    {
        // Three GPR2 batches with the same stream name. A and B differ only in
        // the final attribute index. The third batch repeats B byte for byte.
        using Codec = cacore::codegen::CodeGenBindingCodec<VertexInputsDescriptor>;
        std::vector<uint8_t> wire, descriptor;
        auto put = [&](uint32_t v) { Codec::WriteValue(wire, v); };
        auto layout = Layout(false);
        Codec::Serialize(layout, descriptor);
        const auto bytes = static_cast<uint32_t>(descriptor.size());
        put(0x32525047u); put(3520593689u); put(24u + 3u * (28u + bytes));
        put(374812188u); put(0u); put(0u); put(0u); put(4u); put(0x74736574u);
        for (uint32_t index : {0u, 1u, 1u})
        {
            layout.attributes.front().sematicIndex = index;
            Codec::Serialize(layout, descriptor);
            Require(descriptor.size() == bytes, "unequal descriptor lengths in layout probe");
            put(1482369461u); put(20u + bytes); put(2954184050u);
            put(3625139221u); put(4u); put(0x74736574u); put(bytes);
            wire.insert(wire.end(), descriptor.begin(), descriptor.end());
        }

        GPUGraph graph;
        auto replay = [&](int32_t error, size_t count) {
            graphics_backend__GPUGraph__Rast(&graph, wire.data(), wire.size());
            Require(graphics_backend__GPUGraph__LastErrorCode(&graph) == error &&
                graph.GetRenderPasses().size() == count && graph.GetGraphStages().size() == count &&
                graph.GetPassIndices().size() == count, "layout replay error or partial append");
        };
        replay(0, 1);
        auto const layoutHash = wire.size() - bytes + sizeof(uint32_t) + sizeof(uint64_t);
        wire[layoutHash] ^= 1u;
        replay(graphics_backend__GPUGraph_ERROR_BAD_BLOCK_LAYOUT, 1);
        wire[layoutHash] ^= 1u;
        replay(0, 2);
        // A layout hit must not authorize the following null SetParam token.
        const auto lastBatchSize = wire.size() - bytes - 24u;
        put(2504875862u); put(4u); put(0x74736574u); put(0u); put(0u);
        const uint32_t rootBytes = static_cast<uint32_t>(wire.size() - 12u);
        const uint32_t batchBytes = 20u + bytes + 20u;
        std::memcpy(wire.data() + 8u, &rootBytes, sizeof(rootBytes));
        std::memcpy(wire.data() + lastBatchSize, &batchBytes, sizeof(batchBytes));
        replay(graphics_backend__GPUGraph_ERROR_BAD_OBJECT_HANDLE, 2);
        std::fill(wire.begin(), wire.end(), 0);
        for (auto const& pass : graph.GetRenderPasses())
        {
            auto const& batches = pass.GetDrawCallBatches();
            Require(batches.size() == 3, "layout batch count");
            for (size_t i = 0; i < batches.size(); ++i)
            {
                auto const& key = batches[i].m_VertexInputDescs.at(CANAME("test"));
                layout.attributes.front().sematicIndex = i == 0 ? 0u : 1u;
                Require(key.Valid() && key.Get().attributes == layout.attributes &&
                    key == cacore::HashObj<VertexInputsDescriptor>(layout), "aliased replay layout or key");
            }
        }
    }

    // Exercise the actual generated ABI with a local graph and named resources only.
    // The valid blocks are positive controls for every corruption below.
    void CheckGraphCapacity()
    {
        for (size_t hint : {0u, 1u, 2u, 4u})
        {
            auto batch = DrawCallBatch::New();
            batch.ReserveDrawCalls(hint);
            auto capacity = batch.m_DrawCalls.capacity();
            Require(batch.m_DrawCalls.empty() && capacity >= hint, "reserve appended records or ignored hint");
            for (uint32_t i = 0; i < 2; ++i)
            {
                batch.DrawCall(DrawCall::New().Draw(3 + i));
                if (i < hint) Require(batch.m_DrawCalls.capacity() == capacity, "growth within hint");
            }
            batch.ReserveDrawCalls(0);
            Require(batch.m_DrawCalls.size() == 2 && batch.m_DrawCalls[0].GetDrawInfo().vertexCount == 3 &&
                batch.m_DrawCalls[1].GetDrawInfo().vertexCount == 4, "hint changed append semantics");
        }

        GPUGraph graph;
        auto submit = [&](auto const& block, bool valid, char const* reason) {
            auto const count = graph.GetRenderPasses().size() + (valid ? 1u : 0u);
            graphics_backend__GPUGraph__Rast(&graph, reinterpret_cast<uint8_t const*>(block.data()),
                block.size() * sizeof(block.front()));
            auto error = graphics_backend__GPUGraph__LastErrorCode(&graph);
            Require(error == (valid ? 0 : graphics_backend__GPUGraph_ERROR_BAD_BLOCK_PAYLOAD), reason);
            Require(graph.GetRenderPasses().size() == count && graph.GetGraphStages().size() == count &&
                graph.GetPassIndices().size() == count, reason);
            for (size_t i = 0; i < count; ++i)
            {
                auto const& batches = graph.GetRenderPasses()[i].GetDrawCallBatches();
                Require(graph.GetGraphStages()[i] == GPUGraph::EGraphStageType::eRenderPass &&
                    graph.GetPassIndices()[i] == i && batches.size() == 1 && batches[0].m_DrawCalls.size() == 2 &&
                    batches[0].m_DrawCalls[0].GetDrawInfo().vertexCount == 3 &&
                    batches[0].m_DrawCalls[1].GetDrawInfo().vertexCount == 4, reason);
            }
        };

        // Field codec v1. Its native writer omits input-only arrays, so explicitly
        // encode the packed pipeline: empty path, depth, raster, 8 blends, MSAA,
        // topology and two rectangles. All sizes below are wire sizes, not sizeof.
        using Codec = cacore::codegen::CodeGenBindingCodec<RenderPass>;
        std::vector<uint8_t> fields;
        auto zero = [&](size_t bytes) { fields.insert(fields.end(), bytes, uint8_t{}); };
        auto put = [&](auto value) { Codec::WriteValue(fields, value); };
        constexpr size_t pipelineBytes = 8 + 63 + 18 + 8 * 26 + 4 + 4 + 32;
        put(1u);
        put(Codec::kTypeNameHash);
        put(Codec::kLayoutHash);
        zero(pipelineBytes + 16); // pass pipeline, empty parameters and attachment configs
        put(uint64_t{1});
        zero(pipelineBytes);
        auto const drawCount = fields.size();
        put(uint64_t{2});
        for (auto vertices : {3u, 4u})
        {
            zero(8); // empty vertex bindings
            put(2u); // invalid index buffer
            zero(16 + 5 + 1 + 12); // handle and name, index format and offset, indexed flag, draw prefix
            put(vertices);
            put(0u);
            put(1u);
            zero(32); // viewport and scissor
        }
        zero(16 + 32 + 8 + 1 + 8); // batch maps and rectangles, attachments, depth flag, name
        submit(fields, true, "field control failed");
        for (uint64_t count : {UINT64_MAX, UINT64_MAX / sizeof(DrawCall) + 1, uint64_t{200}})
        {
            auto bad = fields;
            std::memcpy(bad.data() + drawCount, &count, sizeof(count));
            submit(bad, false, "invalid field count");
        }
        auto shortFields = fields;
        shortFields.pop_back();
        submit(shortFields, false, "truncated field suffix");
        submit(fields, true, "field recovery failed");

        // Frozen GPR2 wire fixture. New("test"), then one batch with two draws.
        constexpr uint32_t append = 360413930u, create = 3430595283u, draw = 3022190286u;
        std::vector<uint32_t> replay{
            0x32525047u, 3520593689u, 100u,
            374812188u, 0u, 0u, 0u, 4u, 0x74736574u,
            1482369461u, 68u, 2954184050u,
            append, 24u, create, draw, 3u, 1u, 0u, 0u,
            append, 24u, create, draw, 4u, 1u, 0u, 0u
        };
        submit(replay, true, "GPR2 control failed");
        auto bad = replay;
        bad.pop_back();
        submit(bad, false, "truncated GPR2 root");
        bad = replay;
        bad[21] = UINT32_MAX;
        submit(bad, false, "GPR2 draw outside batch");
        bad[21] = 20u;
        submit(bad, false, "truncated last draw");
        bad = replay;
        bad[20] = UINT32_MAX;
        submit(bad, false, "unknown batch command");
        bad = replay;
        bad[23] = UINT32_MAX;
        submit(bad, false, "unknown command inside last draw");
        submit(replay, true, "GPR2 recovery failed");
        CheckReplayLayouts();
        std::cout << "[graph-fixture] verified capacity and atomic rejection" << std::endl;
    }
}
