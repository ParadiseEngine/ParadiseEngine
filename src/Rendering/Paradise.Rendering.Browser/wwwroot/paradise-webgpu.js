// Browser WebGPU resource tables use slots allocated and validated by C# ResourceTable. Creation
// fills a supplied slot; destruction clears it.
// Resource descriptors arrive as JSON. Frames arrive as one binary buffer to avoid per-command
// interop; its layout must match BrowserRenderer.Submit.cs.

const G = {
    device: null,
    context: null,
    canvas: null,
    format: 'bgra8unorm',
    textureCompression: 0, // TextureCompressionFormats bits
    indirectFirstInstance: false,
    maxSampledTextures: 16,
    adapterInfo: '',
    buffers: [],
    textures: [],       // { texture, view } - view is the default full view
    textureViews: [],
    samplers: [],
    bindGroups: [],
    bindGroupLayouts: [],
    // Entries of buildPipeline, not GPU pipelines: a slot is taken before its pipeline is built.
    pipelines: [],
    pipelineLayouts: [],
    // Separate table from render pipelines: setPipeline is type-checked per pass kind, and the
    // C# side allocates slots per table (slot index == array index here).
    computePipelines: [],
    computePipelineLayouts: [],
    modules: [],
    // Canonical layout JSON -> { key, layout, users }, shared by live groups and pipelines.
    layoutCache: new Map(),
    lastError: '',
    // Whether the last frame rendered went to the GPU, and who waits for the next one that does (frameDrawn).
    frameSubmitted: false,
    frameWaiters: [],
    // One session per page: set from the first line of init until dispose, so a second init
    // cannot overwrite the live device and tables, even while the first is still awaiting.
    sessionActive: false,
    generation: 0,
};

function put(table, slot, value) {
    while (table.length <= slot) table.push(null);
    table[slot] = value;
}

// C# hands us either a byte[] (copied to a Uint8Array) or a MemoryView over wasm memory; both
// answer to this.
function toBytes(view) {
    return view instanceof Uint8Array ? view : view.slice();
}

function acquireLayout(layoutJson) {
    let entry = G.layoutCache.get(layoutJson);
    if (!entry) {
        entry = { key: layoutJson, layout: G.device.createBindGroupLayout({ entries: JSON.parse(layoutJson) }), users: 0 };
        G.layoutCache.set(layoutJson, entry);
    }
    entry.users++;
    return entry;
}

function releaseLayout(entry) {
    if (entry && --entry.users === 0) G.layoutCache.delete(entry.key);
}

function releaseLayouts(entries) {
    if (entries) for (const entry of entries) releaseLayout(entry);
}

function acquirePipelineLayout(groups) {
    const dependencies = [];
    try {
        if (!groups) return { layout: 'auto', dependencies };
        for (const group of groups) dependencies.push(acquireLayout(JSON.stringify(group)));
        const layout = G.device.createPipelineLayout({ bindGroupLayouts: dependencies.map((entry) => entry.layout) });
        return { layout, dependencies };
    } catch (error) {
        releaseLayouts(dependencies);
        throw error;
    }
}

// ---- device / surface ----

// Bit values mirror C# TextureCompressionFormats. Request each offered family independently;
// the transcoder picks among the features granted to this device.
const COMPRESSION_FEATURES = [
    ['texture-compression-bc', 1],
    ['texture-compression-etc2', 2],
    ['texture-compression-astc', 4],
];

// WebGPU's default maxSampledTexturesPerShaderStage, which every device grants.
const DEFAULT_MAX_SAMPLED_TEXTURES = 16;

export async function init(canvasSelector, width, height) {
    if (G.sessionActive) {
        throw new Error('A Paradise WebGPU session is already active on this page; dispose it before initializing another.');
    }
    G.sessionActive = true;
    // dispose() advances the generation. An init that finds it moved after an await was disposed
    // while waiting: it destroys only what it created and leaves G, which may hold a newer session.
    const generation = ++G.generation;
    const disposedWhileWaiting = () => G.generation !== generation;
    let device = null;
    try {
        if (!navigator.gpu) throw new Error('navigator.gpu is missing - this browser has no WebGPU support.');
        const adapter = await navigator.gpu.requestAdapter({ powerPreference: 'high-performance' });
        if (disposedWhileWaiting()) throw new Error('The WebGPU session was disposed while it was initializing.');
        if (!adapter) throw new Error('navigator.gpu.requestAdapter returned null - no WebGPU adapter available.');

        const compression = COMPRESSION_FEATURES.filter(([feature]) => adapter.features.has(feature));
        const indirectFirstInstance = adapter.features.has('indirect-first-instance');
        const requiredFeatures = compression.map(([feature]) => feature);
        if (indirectFirstInstance) requiredFeatures.push('indirect-first-instance');
        // The one limit raised over WebGPU's defaults, to what the adapter offers and no more: asking for more
        // than that would refuse the device.
        const maxSampledTextures = Math.max(DEFAULT_MAX_SAMPLED_TEXTURES,
            adapter.limits?.maxSampledTexturesPerShaderStage ?? DEFAULT_MAX_SAMPLED_TEXTURES);
        const requiredLimits = maxSampledTextures > DEFAULT_MAX_SAMPLED_TEXTURES
            ? { maxSampledTexturesPerShaderStage: maxSampledTextures } : {};
        device = await adapter.requestDevice({
            label: 'Paradise.Rendering.Browser',
            requiredFeatures,
            requiredLimits,
        });
        if (disposedWhileWaiting()) throw new Error('The WebGPU session was disposed while it was initializing.');
        G.device = device;

        // Queue the first asynchronous failure for the managed host and log each reported error.
        G.device.addEventListener('uncapturederror', (e) => {
            if (G.device !== device) return;
            const message = (e.error && e.error.message) ? e.error.message : String(e.error);
            if (!G.lastError) G.lastError = message;
            console.error('[paradise-webgpu] uncaptured error:', message);
        });
        G.device.lost.then((info) => {
            if (G.device !== device) return;
            const message = `device lost (${info.reason}): ${info.message}`;
            if (!G.lastError) G.lastError = message;
            console.error('[paradise-webgpu]', message);
        });

        const canvas = document.querySelector(canvasSelector);
        if (!canvas) throw new Error(`No canvas matches selector '${canvasSelector}'.`);
        // Clamped like resize(): the canvas is the size the renderer reports, whatever it was before.
        canvas.width = Math.max(1, width);
        canvas.height = Math.max(1, height);
        G.canvas = canvas;
        G.context = canvas.getContext('webgpu');
        if (!G.context) throw new Error("canvas.getContext('webgpu') returned null.");
        G.format = navigator.gpu.getPreferredCanvasFormat();
        G.context.configure({ device: G.device, format: G.format, alphaMode: 'opaque' });

        const info = adapter.info;
        G.textureCompression = compression.reduce((bits, [, bit]) => bits | bit, 0);
        G.indirectFirstInstance = indirectFirstInstance;
        G.maxSampledTextures = maxSampledTextures;
        G.adapterInfo = info ? [info.vendor, info.architecture, info.device].filter(Boolean).join(' ') : 'adapter-info-unavailable';
        return G.format;
    } catch (error) {
        // Every failure releases the session; a stale init touches only its own device.
        if (!disposedWhileWaiting()) dispose();
        else if (device) device.destroy();
        throw error;
    }
}

// WebGPU guarantees this is at most 256; C# clamps up so uniform ring layouts stay adapter
// independent.
export function uniformBufferOffsetAlignment() {
    return G.device.limits.minUniformBufferOffsetAlignment;
}

export function textureCompression() {
    return G.textureCompression;
}

export function indirectFirstInstance() {
    return G.indirectFirstInstance === true;
}

export function maxSampledTexturesPerShaderStage() {
    return G.maxSampledTextures;
}

export function adapterInfo() {
    return G.adapterInfo;
}

export function resize(width, height) {
    if (!G.canvas) return;
    G.canvas.width = Math.max(1, width);
    G.canvas.height = Math.max(1, height);
    // Reconfiguring after a size change drops the stale swapchain textures; the format and device
    // are unchanged.
    G.context.configure({ device: G.device, format: G.format, alphaMode: 'opaque' });
}

// Returns the first error seen since the last call, and clears it. Hosts poll this to turn silent
// GPU validation failures into a visible status.
export function takeError() {
    const error = G.lastError;
    G.lastError = '';
    return error;
}

export function dispose() {
    const device = G.device;
    const context = G.context;
    G.device = null;
    G.context = null;
    G.canvas = null;
    for (const table of [G.buffers, G.textures, G.textureViews, G.samplers, G.bindGroups,
        G.bindGroupLayouts, G.pipelines, G.pipelineLayouts, G.computePipelines,
        G.computePipelineLayouts, G.modules]) table.length = 0;
    G.layoutCache.clear();
    G.lastError = '';
    G.frameSubmitted = false;
    const waiters = G.frameWaiters.splice(0);
    G.adapterInfo = '';
    G.textureCompression = 0;
    G.indirectFirstInstance = false;
    G.maxSampledTextures = DEFAULT_MAX_SAMPLED_TEXTURES;
    G.sessionActive = false;
    G.generation++;
    for (const waiter of waiters) waiter.reject(new Error('The WebGPU session was disposed before a frame was drawn.'));
    try { if (context) context.unconfigure(); }
    finally { if (device) device.destroy(); }
}

// ---- shader modules ----

export function createShaderModule(slot, wgsl, label) {
    put(G.modules, slot, G.device.createShaderModule({ code: wgsl, label }));
}

export function destroyShaderModule(slot) {
    G.modules[slot] = null;
}

// ---- buffers ----

export function createBuffer(slot, size, usage, label) {
    put(G.buffers, slot, G.device.createBuffer({ size, usage, label }));
}

export function writeBuffer(index, offset, data) {
    G.device.queue.writeBuffer(G.buffers[index], offset, toBytes(data));
}

export function destroyBuffer(index) {
    const buffer = G.buffers[index];
    if (buffer) buffer.destroy();
    G.buffers[index] = null;
}

// ---- textures / views / samplers ----

export function createTexture(slot, descJson) {
    const d = JSON.parse(descJson);
    const texture = G.device.createTexture({
        label: d.label,
        size: { width: d.width, height: d.height, depthOrArrayLayers: d.layers },
        mipLevelCount: d.mips,
        sampleCount: d.samples,
        dimension: d.dimension,
        format: d.format,
        usage: d.usage,
    });
    // One default full view per texture mirrors the Dawn backend's TextureEntry: bind groups that
    // name a texture (rather than an explicit view) and depth attachments without a DepthView use it.
    put(G.textures, slot, { texture, view: texture.createView() });
}

export function writeTexture(index, mipLevel, data, bytesPerRow, rowsPerImage, width, height, depthOrArrayLayers) {
    G.device.queue.writeTexture(
        { texture: G.textures[index].texture, mipLevel },
        toBytes(data),
        { bytesPerRow, rowsPerImage },
        { width, height, depthOrArrayLayers });
}

export function writeTextureRegion(index, mipLevel, originX, originY, data, bytesPerRow, width, height) {
    G.device.queue.writeTexture(
        { texture: G.textures[index].texture, mipLevel, origin: { x: originX, y: originY, z: 0 } },
        toBytes(data),
        { bytesPerRow, rowsPerImage: height },
        { width, height, depthOrArrayLayers: 1 });
}

export function destroyTexture(index) {
    const entry = G.textures[index];
    if (entry) entry.texture.destroy();
    G.textures[index] = null;
}

export function createTextureView(slot, textureIndex, dimension, baseArrayLayer, arrayLayerCount, baseMipLevel, mipLevelCount, label) {
    const view = G.textures[textureIndex].texture.createView({
        label,
        dimension,
        baseArrayLayer,
        arrayLayerCount,
        baseMipLevel,
        mipLevelCount,
    });
    put(G.textureViews, slot, view);
}

export function destroyTextureView(index) {
    // Views have no explicit destroy in WebGPU; dropping the reference is the whole teardown.
    G.textureViews[index] = null;
}

export function createSampler(slot, descJson) {
    const d = JSON.parse(descJson);
    const desc = {
        label: d.label,
        addressModeU: d.addressU,
        addressModeV: d.addressV,
        addressModeW: d.addressW,
        magFilter: d.magFilter,
        minFilter: d.minFilter,
        mipmapFilter: d.mipFilter,
        maxAnisotropy: d.maxAnisotropy,
    };
    // A compare function selects a comparison sampler for shadow-map depth tests.
    if (d.compare) desc.compare = d.compare;
    put(G.samplers, slot, G.device.createSampler(desc));
}

export function destroySampler(index) {
    G.samplers[index] = null;
}

// ---- bind groups ----

export function createBindGroup(slot, layoutJson, entriesJson, label) {
    const entries = JSON.parse(entriesJson).map((e) => {
        let resource;
        switch (e.kind) {
            case 0: resource = { buffer: G.buffers[e.index], offset: e.offset, size: e.size }; break;
            case 1: resource = G.textures[e.index].view; break;
            case 2: resource = G.samplers[e.index]; break;
            default: resource = G.textureViews[e.index]; break;
        }
        return { binding: e.binding, resource };
    });
    const layout = acquireLayout(layoutJson);
    try {
        put(G.bindGroups, slot, G.device.createBindGroup({ label, layout: layout.layout, entries }));
        put(G.bindGroupLayouts, slot, layout);
    } catch (error) {
        releaseLayout(layout);
        throw error;
    }
}

export function destroyBindGroup(index) {
    G.bindGroups[index] = null;
    releaseLayout(G.bindGroupLayouts[index]);
    G.bindGroupLayouts[index] = null;
}

// ---- pipelines ----

// Browsers build a pipeline from the synchronous calls one after another, and those from the asynchronous
// ones in parallel. The entry holds the pipeline once it is built; until then buildNow() builds it at once.
// A build that ends late writes only to its own entry, so a slot given away again, or a new session's, is
// never touched.
function buildPipeline(createAsync, create) {
    const device = G.device;
    const entry = { pipeline: null, error: null, buildNow: null };
    const settle = (pipeline) => {
        entry.pipeline = pipeline;
        entry.buildNow = null;
    };
    entry.buildNow = () => settle(create(device));
    createAsync(device).then(
        (pipeline) => { if (!entry.pipeline) settle(pipeline); },
        () => {
            // A rejection reaches nobody else. Creating the pipeline again synchronously reports the same
            // failure as an uncaptured error, and leaves an invalid pipeline to bind, as before.
            if (entry.pipeline || G.device !== device) return;
            try {
                entry.buildNow();
            } catch (error) {
                entry.error = error;
                entry.buildNow = null;
                if (!G.lastError) G.lastError = error.message;
                console.error('[paradise-webgpu] pipeline creation failed:', error.message);
            }
        });
    return entry;
}

function builtPipeline(entry) {
    if (entry.error) throw entry.error;
    return entry.pipeline;
}

export function createPipeline(slot, descJson) {
    const d = JSON.parse(descJson);
    const resources = acquirePipelineLayout(d.groups);
    try {
        const desc = {
            label: d.label,
            layout: resources.layout,
            vertex: {
                module: G.modules[d.vs],
                entryPoint: d.vsEntry,
                buffers: d.vertexLayouts.map((l) => ({
                    arrayStride: l.stride,
                    stepMode: l.stepMode,
                    attributes: l.attributes,
                })),
            },
            primitive: {
                // The contract's winding and cull mode, exactly as the Dawn backend sets them.
                topology: d.topology,
                frontFace: d.frontFace ?? 'ccw',
                cullMode: d.cullMode ?? 'none',
                ...(d.stripIndexFormat ? { stripIndexFormat: d.stripIndexFormat } : {}),
            },
            multisample: { count: d.samples ?? 1, mask: 0xFFFFFFFF },
        };
        // No fragment stage means a depth-only pipeline (the shadow caster): legal in WebGPU as long as
        // a depth-stencil state is present. A depth-only fragment stage (an alpha-tested caster) has
        // no color format and writes no target.
        if (d.fs >= 0) {
            desc.fragment = {
                module: G.modules[d.fs],
                entryPoint: d.fsEntry,
                // colorFormats names attachment 0 and up; every target takes the same blend.
                targets: (d.colorFormats ?? [])
                    .map(format => ({ format, blend: blendState(d.blend), writeMask: GPUColorWrite.ALL })),
            };
        }
        if (d.depth) {
            desc.depthStencil = {
                format: d.depth.format,
                depthWriteEnabled: d.depth.write,
                depthCompare: d.depth.compare,
            };
        }
        put(G.pipelines, slot, buildPipeline(
            (device) => device.createRenderPipelineAsync(desc),
            (device) => device.createRenderPipeline(desc)));
        put(G.pipelineLayouts, slot, resources.dependencies);
    } catch (error) {
        releaseLayouts(resources.dependencies);
        throw error;
    }
}

function blendState(mode) {
    switch (mode) {
        case 1: return {
            color: { operation: 'add', srcFactor: 'src-alpha', dstFactor: 'one-minus-src-alpha' },
            alpha: { operation: 'add', srcFactor: 'one', dstFactor: 'one-minus-src-alpha' },
        };
        case 2: return {
            color: { operation: 'add', srcFactor: 'one', dstFactor: 'one' },
            alpha: { operation: 'add', srcFactor: 'one', dstFactor: 'one' },
        };
        default: return undefined;
    }
}

export function destroyPipeline(index) {
    G.pipelines[index] = null;
    releaseLayouts(G.pipelineLayouts[index]);
    G.pipelineLayouts[index] = null;
}

export function createComputePipeline(slot, descJson) {
    const d = JSON.parse(descJson);
    const resources = acquirePipelineLayout(d.groups);
    try {
        const desc = {
            label: d.label,
            layout: resources.layout,
            compute: { module: G.modules[d.cs], entryPoint: d.csEntry },
        };
        put(G.computePipelines, slot, buildPipeline(
            (device) => device.createComputePipelineAsync(desc),
            (device) => device.createComputePipeline(desc)));
        put(G.computePipelineLayouts, slot, resources.dependencies);
    } catch (error) {
        releaseLayouts(resources.dependencies);
        throw error;
    }
}

export function destroyComputePipeline(index) {
    G.computePipelines[index] = null;
    releaseLayouts(G.computePipelineLayouts[index]);
    G.computePipelineLayouts[index] = null;
}

// ---- frame submission ----

// Binary record sizes; mirrored by BrowserRenderer.Submit.cs. The frame buffer is
// [passCount x PASS_STRIDE bytes][opCount x OP_STRIDE bytes], little-endian throughout.
const PASS_STRIDE = 288;
const OP_STRIDE = 48;
// A pass record: the color count, the depth attachment from byte 4, then one COLOR_STRIDE slot per
// color attachment from COLORS_OFFSET.
const COLORS_OFFSET = 28;
const COLOR_STRIDE = 32;

const LOAD_OPS = ['load', 'clear'];
const STORE_OPS = ['store', 'discard'];

// The two opcodes that bind a pipeline, as submitFrame decodes them.
const OP_SET_PIPELINE = 2;
const OP_SET_COMPUTE_PIPELINE = 11;

// Whether every pipeline the frame binds is built. One that is not is built at once unless the frame may be held.
function pipelinesReady(dv, opBase, opCount, mayHold) {
    for (let i = 0; i < opCount; i++) {
        const o = opBase + i * OP_STRIDE;
        const op = dv.getUint8(o);
        if (op !== OP_SET_PIPELINE && op !== OP_SET_COMPUTE_PIPELINE) continue;
        const entry = (op === OP_SET_PIPELINE ? G.pipelines : G.computePipelines)[dv.getUint32(o + 4, true)];
        if (!entry.buildNow) continue;
        if (mayHold) return false;
        entry.buildNow();
    }
    return true;
}

// Resolves once the GPU has finished the last frame rendered; where that one was held, or none was rendered
// yet, the next frame that is submitted.
export function frameDrawn() {
    if (G.frameSubmitted) return G.device.queue.onSubmittedWorkDone();
    return new Promise((resolve, reject) => G.frameWaiters.push({ resolve, reject }));
}

function frameWentOut() {
    G.frameSubmitted = true;
    if (G.frameWaiters.length === 0) return;
    const waiters = G.frameWaiters.splice(0);
    G.device.queue.onSubmittedWorkDone().then(
        () => { for (const waiter of waiters) waiter.resolve(); },
        (error) => { for (const waiter of waiters) waiter.reject(error); });
}

// Returns false, having run nothing, when mayHold is set and a pipeline the frame binds is still being built.
// isFrame tells a frame from offscreen work, which frameDrawn does not wait for.
export function submitFrame(frame, passCount, opCount, isFrame, mayHold) {
    const bytes = toBytes(frame);
    const dv = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
    const opBase = passCount * PASS_STRIDE;
    if (!pipelinesReady(dv, opBase, opCount, mayHold)) {
        if (isFrame) G.frameSubmitted = false;
        return false;
    }

    const encoder = G.device.createCommandEncoder();
    let backbuffer = null;
    let pass = null;

    for (let i = 0; i < opCount; i++) {
        const o = opBase + i * OP_STRIDE;
        switch (dv.getUint8(o)) {
            case 0: { // BeginPass
                const p = dv.getUint32(o + 4, true) * PASS_STRIDE;
                const colorCount = dv.getUint32(p, true);
                const desc = { colorAttachments: [] };
                for (let slot = 0; slot < colorCount; slot++) {
                    const c = p + COLORS_OFFSET + slot * COLOR_STRIDE;
                    const viewIndex = dv.getInt32(c + 8, true);
                    const resolveIndex = dv.getInt32(c + 28, true);
                    if (viewIndex < 0 && backbuffer === null) backbuffer = G.context.getCurrentTexture().createView();
                    desc.colorAttachments.push({
                        view: viewIndex < 0 ? backbuffer : G.textureViews[viewIndex],
                        loadOp: LOAD_OPS[dv.getUint32(c, true)],
                        storeOp: STORE_OPS[dv.getUint32(c + 4, true)],
                        clearValue: {
                            r: dv.getFloat32(c + 12, true),
                            g: dv.getFloat32(c + 16, true),
                            b: dv.getFloat32(c + 20, true),
                            a: dv.getFloat32(c + 24, true),
                        },
                        // A multisampled view is averaged into this single-sampled one as the pass ends.
                        ...(resolveIndex >= 0 ? { resolveTarget: G.textureViews[resolveIndex] } : {}),
                    });
                }
                if (dv.getInt32(p + 4, true) !== 0) {
                    const depthViewIndex = dv.getInt32(p + 12, true);
                    desc.depthStencilAttachment = {
                        view: depthViewIndex < 0
                            ? G.textures[dv.getInt32(p + 8, true)].view
                            : G.textureViews[depthViewIndex],
                        depthLoadOp: LOAD_OPS[dv.getUint32(p + 16, true)],
                        depthStoreOp: STORE_OPS[dv.getUint32(p + 20, true)],
                        depthClearValue: dv.getFloat32(p + 24, true),
                    };
                }
                pass = encoder.beginRenderPass(desc);
                break;
            }
            case 1: // EndPass
                pass.end();
                pass = null;
                break;
            case 2: // SetPipeline
                pass.setPipeline(builtPipeline(G.pipelines[dv.getUint32(o + 4, true)]));
                break;
            case 3: // SetVertexBuffer
                pass.setVertexBuffer(
                    dv.getUint32(o + 4, true), G.buffers[dv.getUint32(o + 8, true)],
                    dv.getFloat64(o + 32, true), dv.getFloat64(o + 40, true));
                break;
            case 4: // SetIndexBuffer
                pass.setIndexBuffer(
                    G.buffers[dv.getUint32(o + 4, true)], dv.getUint32(o + 8, true) === 0 ? 'uint16' : 'uint32',
                    dv.getFloat64(o + 32, true), dv.getFloat64(o + 40, true));
                break;
            case 5: { // SetBindGroup
                const group = G.bindGroups[dv.getUint32(o + 8, true)];
                if (dv.getUint32(o + 12, true) !== 0) {
                    pass.setBindGroup(dv.getUint32(o + 4, true), group, [dv.getUint32(o + 16, true)]);
                } else {
                    pass.setBindGroup(dv.getUint32(o + 4, true), group);
                }
                break;
            }
            case 6: // Draw
                pass.draw(
                    dv.getUint32(o + 4, true), dv.getUint32(o + 8, true),
                    dv.getUint32(o + 12, true), dv.getUint32(o + 16, true));
                break;
            case 7: // DrawIndexed
                pass.drawIndexed(
                    dv.getUint32(o + 4, true), dv.getUint32(o + 8, true), dv.getUint32(o + 12, true),
                    dv.getInt32(o + 16, true), dv.getUint32(o + 20, true));
                break;
            case 8: // SetViewport
                pass.setViewport(
                    dv.getFloat32(o + 4, true), dv.getFloat32(o + 8, true), dv.getFloat32(o + 12, true),
                    dv.getFloat32(o + 16, true), dv.getFloat32(o + 20, true), dv.getFloat32(o + 24, true));
                break;
            // Compute passes have no pass-table record (no attachments). `pass` holds either
            // encoder kind — setBindGroup (case 5) is signature-identical on both, and the
            // pipeline opcode (2 vs 11) selects the resource table, so no mode flag is needed.
            case 9: // BeginComputePass
                pass = encoder.beginComputePass();
                break;
            case 10: // EndComputePass
                pass.end();
                pass = null;
                break;
            case 11: // SetComputePipeline
                pass.setPipeline(builtPipeline(G.computePipelines[dv.getUint32(o + 4, true)]));
                break;
            case 12: // Dispatch
                pass.dispatchWorkgroups(
                    dv.getUint32(o + 4, true), dv.getUint32(o + 8, true), dv.getUint32(o + 12, true));
                break;
            case 13: // DrawIndexedIndirect
                pass.drawIndexedIndirect(G.buffers[dv.getUint32(o + 4, true)], dv.getFloat64(o + 32, true));
                break;
            case 14: // HostPass: native callbacks have no browser implementation.
                break;
            case 15: // SetScissorRect
                pass.setScissorRect(
                    dv.getUint32(o + 4, true), dv.getUint32(o + 8, true),
                    dv.getUint32(o + 12, true), dv.getUint32(o + 16, true));
                break;
            case 16: { // MultiDrawIndexedIndirect: browsers have no multi-draw, so one call per record.
                const buffer = G.buffers[dv.getUint32(o + 4, true)];
                const offset = dv.getFloat64(o + 32, true);
                const count = dv.getUint32(o + 8, true);
                for (let d = 0; d < count; d++) pass.drawIndexedIndirect(buffer, offset + d * 20);
                break;
            }
            // Native backends' optional features: BrowserRenderer refuses them, so no frame carries one.
            case 17: // MultiDrawIndexedIndirectCount
            case 18: // DrawMeshTasks
            case 19: // SetRayTracingPipeline
            case 20: // TraceRays
                throw new Error(`Render command opcode ${dv.getUint8(o)} needs a native backend.`);
            default:
                throw new Error(`Unknown render command opcode ${dv.getUint8(o)}.`);
        }
    }

    G.device.queue.submit([encoder.finish()]);
    if (isFrame) frameWentOut();
    return true;
}
