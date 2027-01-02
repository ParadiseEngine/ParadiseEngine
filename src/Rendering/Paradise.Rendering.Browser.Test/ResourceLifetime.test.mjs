import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';

const source = await readFile(new URL('../Paradise.Rendering.Browser/wwwroot/paradise-webgpu.js', import.meta.url), 'utf8');
let moduleId = 0;

async function createFixture({ initialize = true, canvasAvailable = true, contextAvailable = true, configureFails = false } = {}) {
    const shim = await import(`data:text/javascript;base64,${Buffer.from(`${source}\nexport { G as state };`).toString('base64')}#${moduleId++}`);
    const counts = new Map();
    const listeners = new Map();
    let fail = '';
    let gate = null;
    // An asynchronous build ends when the test opens the gate, or at once without one.
    const createAsync = async (kind, descriptor) => {
        if (gate) await gate;
        if (fail === kind) throw new Error(`Rejected ${kind}`);
        counts.set(`${kind}Async`, (counts.get(`${kind}Async`) ?? 0) + 1);
        return { kind, descriptor };
    };
    const create = (kind, descriptor) => {
        if (fail === kind) throw new Error(`Failed ${kind}`);
        counts.set(kind, (counts.get(kind) ?? 0) + 1);
        return { kind, descriptor };
    };
    // Each requestDevice gets its own device, as a browser's does, so late events from a
    // disposed session can be told apart from the live one's.
    const makeDevice = () => {
        let loseDevice;
        return {
            limits: { minUniformBufferOffsetAlignment: 256 },
            addEventListener: (name, callback) => listeners.set(name, callback),
            lost: new Promise((resolve) => { loseDevice = resolve; }),
            destroy: () => { counts.set('destroy', (counts.get('destroy') ?? 0) + 1); loseDevice({ reason: 'destroyed', message: '' }); },
            createShaderModule: (descriptor) => create('shader', descriptor),
            createBindGroupLayout: (descriptor) => create('layout', descriptor),
            createPipelineLayout: (descriptor) => create('pipelineLayout', descriptor),
            createRenderPipeline: (descriptor) => create('renderPipeline', descriptor),
            createComputePipeline: (descriptor) => create('computePipeline', descriptor),
            createRenderPipelineAsync: (descriptor) => createAsync('renderPipeline', descriptor),
            createComputePipelineAsync: (descriptor) => createAsync('computePipeline', descriptor),
            createBindGroup: (descriptor) => create('bindGroup', descriptor),
        };
    };
    const context = {
        configure: () => { if (configureFails) throw new Error('Canvas configuration failed.'); },
        unconfigure: () => counts.set('unconfigure', (counts.get('unconfigure') ?? 0) + 1),
    };
    Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { gpu: {
        requestAdapter: async () => ({ features: new Set(), requestDevice: async () => makeDevice() }),
        getPreferredCanvasFormat: () => 'bgra8unorm',
    } } });
    globalThis.document = { querySelector: () => canvasAvailable
        ? { getContext: () => contextAvailable ? context : null } : null };
    globalThis.GPUColorWrite = { ALL: 15 };
    if (initialize) {
        await shim.init('#canvas', 1, 1);
        shim.createShaderModule(0, 'shader source', 'test');
    }
    const holdBuilds = () => {
        let open;
        gate = new Promise((resolve) => { open = resolve; });
        return () => { gate = null; open(); };
    };
    return { shim, counts, listeners, setFailure: (kind) => { fail = kind; }, holdBuilds };
}

const settled = () => new Promise((resolve) => setImmediate(resolve));

// Gives the live device a queue and an encoder that note what was bound and submitted.
function recordSubmissions(shim) {
    const log = { bound: [], submits: 0, finish: null };
    const pass = { setPipeline: (pipeline) => log.bound.push(pipeline), end: () => {} };
    shim.state.device.createCommandEncoder = () => ({ beginComputePass: () => pass, finish: () => 'commands' });
    shim.state.device.queue = {
        submit: () => { log.submits++; },
        onSubmittedWorkDone: () => new Promise((resolve) => { log.finish = resolve; }),
    };
    return log;
}

// One pass that binds a pipeline: opcode 2 for a render pipeline, 11 for a compute one.
function frameBinding(opcode, slot) {
    const frame = new Uint8Array(3 * 48);
    const dv = new DataView(frame.buffer);
    dv.setUint8(0, 9);
    dv.setUint8(48, opcode);
    dv.setUint32(48 + 4, slot, true);
    dv.setUint8(96, 10);
    return frame;
}

const renderDescriptor = JSON.stringify({
    label: 'render', vs: 0, vsEntry: 'vertex', fs: -1, groups: [[]],
    vertexLayouts: [], topology: 'triangle-list', stripIndexFormat: null,
});
const computeDescriptor = JSON.stringify({ label: 'compute', cs: 0, csEntry: 'compute', groups: [[]] });

test('render pipelines, compute pipelines and groups share layouts until the final owner retires', async () => {
    const { shim, counts } = await createFixture();
    try {
        shim.createPipeline(0, renderDescriptor);
        shim.createComputePipeline(0, computeDescriptor);
        shim.createBindGroup(0, '[]', '[]', 'group');
        assert.equal(counts.get('layout'), 1);
        assert.equal(shim.state.layoutCache.size, 1);
        shim.destroyPipeline(0);
        shim.destroyPipeline(0);
        shim.destroyComputePipeline(0);
        assert.equal(shim.state.layoutCache.size, 1);
        shim.destroyBindGroup(0);
        assert.equal(shim.state.layoutCache.size, 0);
        shim.destroyShaderModule(0);
        assert.equal(shim.state.modules[0], null);

        shim.createShaderModule(0, 'replacement', 'replacement');
        shim.createComputePipeline(0, computeDescriptor);
        assert.equal(counts.get('layout'), 2);
        shim.destroyComputePipeline(0);
        assert.equal(shim.state.layoutCache.size, 0);
    } finally { shim.dispose(); }
});

test('render pipelines take the cull mode and winding they are given', async () => {
    const { shim } = await createFixture();
    try {
        shim.createPipeline(0, JSON.stringify({ ...JSON.parse(renderDescriptor), cullMode: 'back' }));
        shim.createPipeline(1, renderDescriptor);
        shim.createPipeline(2, JSON.stringify({ ...JSON.parse(renderDescriptor), cullMode: 'back', frontFace: 'cw' }));
        await settled();
        const primitive = (slot) => shim.state.pipelines[slot].pipeline.descriptor.primitive;

        assert.equal(primitive(0).cullMode, 'back');
        assert.equal(primitive(0).frontFace, 'ccw');
        // A descriptor from an older managed side, without the fields, draws both sides counter-clockwise.
        assert.equal(primitive(1).cullMode, 'none');
        assert.equal(primitive(1).frontFace, 'ccw');
        // A mirrored draw winds its front faces clockwise.
        assert.equal(primitive(2).frontFace, 'cw');
    } finally { shim.dispose(); }
});

test('a depth-only fragment stage writes no colour target, and a colour pipeline keeps its own', async () => {
    const { shim } = await createFixture();
    try {
        const fragment = { ...JSON.parse(renderDescriptor), fs: 0, fsEntry: 'fragment', blend: 2 };
        shim.createPipeline(0, JSON.stringify({ ...fragment, colorFormats: [] }));
        shim.createPipeline(1, JSON.stringify({ ...fragment, colorFormats: ['rgba16float'] }));
        shim.createPipeline(2, JSON.stringify({ ...fragment, colorFormats: ['rgba16float', 'rgba8unorm', 'bgra8unorm'] }));
        await settled();
        const stage = (slot) => shim.state.pipelines[slot].pipeline.descriptor.fragment;

        assert.equal(stage(0).entryPoint, 'fragment');
        assert.deepEqual(stage(0).targets, []);
        assert.equal(stage(1).targets.length, 1);
        assert.equal(stage(1).targets[0].format, 'rgba16float');
        // Several targets, in attachment order, each with the pipeline's blend.
        const targets = stage(2).targets;
        assert.deepEqual(targets.map(target => target.format), ['rgba16float', 'rgba8unorm', 'bgra8unorm']);
        for (const target of targets) assert.deepEqual(target.blend, targets[0].blend);
        assert.notEqual(targets[0].blend, undefined);
    } finally { shim.dispose(); }
});

test('a pipeline has the samples a pixel it was asked for, and one without', async () => {
    const { shim } = await createFixture();
    try {
        shim.createPipeline(0, renderDescriptor);
        shim.createPipeline(1, JSON.stringify({ ...JSON.parse(renderDescriptor), samples: 4 }));
        // A depth-only one, as for the depth prepass of a multisampled pass.
        shim.createPipeline(2, JSON.stringify({ ...JSON.parse(renderDescriptor), fs: -1, fsEntry: '', colorFormats: [], samples: 4 }));
        await settled();
        const samples = (slot) => shim.state.pipelines[slot].pipeline.descriptor.multisample.count;

        assert.equal(samples(0), 1);
        assert.equal(samples(1), 4);
        assert.equal(samples(2), 4);
        assert.equal(shim.state.pipelines[2].pipeline.descriptor.fragment, undefined);
    } finally { shim.dispose(); }
});

test('a pass record begins a pass with every colour attachment it holds, then its depth', async () => {
    const { shim } = await createFixture();
    try {
        const passes = [];
        shim.state.device.createCommandEncoder = () => ({
            beginRenderPass: (descriptor) => { passes.push(descriptor); return { end: () => {} }; },
            finish: () => 'commands',
        });
        shim.state.device.queue = { submit: () => {} };
        shim.state.context.getCurrentTexture = () => ({ createView: () => 'backbuffer' });
        shim.state.textureViews[3] = 'gbuffer0';
        shim.state.textureViews[5] = 'gbuffer1';
        shim.state.textureViews[7] = 'depthLayer';
        shim.state.textureViews[9] = 'resolved';

        // Mirrors BrowserRenderer.EncodePass: the colour count, the depth attachment from byte 4,
        // then a 32-byte slot per colour attachment from byte 28, which ends with the view it resolves into.
        const passStride = 288;
        const frame = new Uint8Array(passStride + 2 * 48);
        const dv = new DataView(frame.buffer);
        dv.setUint32(0, 3, true);
        dv.setUint32(4, 1, true);
        dv.setUint32(8, 0, true);
        dv.setInt32(12, 7, true);
        dv.setUint32(16, 1, true);
        dv.setUint32(20, 0, true);
        dv.setFloat32(24, 1, true);
        const views = [-1, 3, 5];
        const resolves = [-1, -1, 9];
        for (let slot = 0; slot < 3; slot++) {
            const c = 28 + slot * 32;
            dv.setUint32(c, slot === 0 ? 1 : 0, true);
            dv.setUint32(c + 4, 0, true);
            dv.setInt32(c + 8, views[slot], true);
            dv.setFloat32(c + 12, slot / 4, true);
            dv.setInt32(c + 28, resolves[slot], true);
        }
        // BeginPass 0, then EndPass.
        dv.setUint8(passStride, 0);
        dv.setUint32(passStride + 4, 0, true);
        dv.setUint8(passStride + 48, 1);
        assert.equal(shim.submitFrame(frame, 1, 2, false, false), true);

        assert.equal(passes.length, 1);
        const [pass] = passes;
        assert.deepEqual(pass.colorAttachments.map(attachment => attachment.view), ['backbuffer', 'gbuffer0', 'gbuffer1']);
        assert.deepEqual(pass.colorAttachments.map(attachment => attachment.loadOp), ['clear', 'load', 'load']);
        assert.deepEqual(pass.colorAttachments.map(attachment => attachment.clearValue.r), [0, 0.25, 0.5]);
        // Only a multisampled attachment names a view to be averaged into.
        assert.deepEqual(pass.colorAttachments.map(attachment => attachment.resolveTarget), [undefined, undefined, 'resolved']);
        assert.equal(pass.depthStencilAttachment.view, 'depthLayer');
        assert.equal(pass.depthStencilAttachment.depthLoadOp, 'clear');
        assert.equal(pass.depthStencilAttachment.depthClearValue, 1);
    } finally { shim.dispose(); }
});

for (const kind of ['pipelineLayout', 'bindGroup']) {
    test(`failed ${kind} creation rolls back layout ownership while another group remains live`, async () => {
        const { shim, setFailure } = await createFixture();
        try {
            shim.createBindGroup(0, '[]', '[]', 'survivor');
            setFailure(kind);
            const create = kind === 'bindGroup' ? () => shim.createBindGroup(1, '[]', '[]', 'failed')
                : () => shim.createPipeline(0, renderDescriptor);
            assert.throws(create, new RegExp(`Failed ${kind}`));
            assert.equal(shim.state.layoutCache.size, 1);
            shim.destroyBindGroup(0);
            assert.equal(shim.state.layoutCache.size, 0);
        } finally { shim.dispose(); }
    });
}

const kinds = [
    { kind: 'renderPipeline', opcode: 2, table: 'pipelines', create: (shim, slot) => shim.createPipeline(slot, renderDescriptor), destroy: (shim, slot) => shim.destroyPipeline(slot) },
    { kind: 'computePipeline', opcode: 11, table: 'computePipelines', create: (shim, slot) => shim.createComputePipeline(slot, computeDescriptor), destroy: (shim, slot) => shim.destroyComputePipeline(slot) },
];

for (const { kind, opcode, table, create, destroy } of kinds) {
    test(`a frame that may be held waits for the ${kind} it binds and then draws with it`, async () => {
        const { shim, counts, holdBuilds } = await createFixture();
        try {
            const log = recordSubmissions(shim);
            const open = holdBuilds();
            create(shim, 0);
            create(shim, 1);
            const frame = frameBinding(opcode, 0);

            assert.equal(shim.submitFrame(frame, 0, 3, true, true), false);
            assert.equal(log.submits, 0);
            open();
            await settled();
            assert.equal(shim.submitFrame(frame, 0, 3, true, true), true);

            assert.equal(log.submits, 1);
            assert.deepEqual(log.bound, [shim.state[table][0].pipeline]);
            assert.equal(counts.get(kind), undefined);
            assert.equal(counts.get(`${kind}Async`), 2);
        } finally { shim.dispose(); }
    });

    test(`a frame that must go out builds only the ${kind} it binds at once, and the late build changes nothing`, async () => {
        const { shim, counts, holdBuilds } = await createFixture();
        try {
            const log = recordSubmissions(shim);
            const open = holdBuilds();
            create(shim, 0);
            create(shim, 1);

            assert.equal(shim.submitFrame(frameBinding(opcode, 0), 0, 3, true, false), true);
            const bound = log.bound[0];
            assert.equal(bound.kind, kind);
            assert.equal(counts.get(kind), 1);

            open();
            await settled();
            assert.equal(shim.state[table][0].pipeline, bound);
        } finally { shim.dispose(); }
    });

    test(`a rejected ${kind} is created again synchronously, which reports it, and no longer holds frames`, async () => {
        const { shim, setFailure } = await createFixture();
        try {
            recordSubmissions(shim);
            // A browser rejects the asynchronous call, and answers the synchronous one with an invalid pipeline.
            setFailure(kind);
            const createNow = kind === 'renderPipeline' ? 'createRenderPipeline' : 'createComputePipeline';
            shim.state.device[createNow] = () => 'invalid pipeline';
            create(shim, 0);
            await settled();

            assert.equal(shim.state[table][0].pipeline, 'invalid pipeline');
            assert.equal(shim.submitFrame(frameBinding(opcode, 0), 0, 3, true, true), true);
        } finally { shim.dispose(); }
    });

    test(`a ${kind} both calls refuse is reported by takeError and by the frame that binds it`, async () => {
        const { shim, setFailure } = await createFixture();
        try {
            recordSubmissions(shim);
            setFailure(kind);
            create(shim, 0);
            await settled();

            assert.equal(shim.takeError(), `Failed ${kind}`);
            assert.throws(() => shim.submitFrame(frameBinding(opcode, 0), 0, 3, true, true), new RegExp(`Failed ${kind}`));
        } finally { shim.dispose(); }
    });

    test(`a ${kind} destroyed while it is built does not fill the slot given away again`, async () => {
        const { shim, holdBuilds } = await createFixture();
        try {
            const open = holdBuilds();
            create(shim, 0);
            const first = shim.state[table][0];
            destroy(shim, 0);
            assert.equal(shim.state.layoutCache.size, 0);
            open();
            await settled();
            assert.equal(shim.state[table][0], null);

            const openAgain = holdBuilds();
            create(shim, 0);
            const second = shim.state[table][0];
            destroy(shim, 0);
            create(shim, 0);
            const third = shim.state[table][0];
            openAgain();
            await settled();
            assert.equal(shim.state[table][0], third);
            assert.notEqual(third.pipeline, first.pipeline);
            assert.notEqual(third.pipeline, second.pipeline);
        } finally { shim.dispose(); }
    });

    test(`a ${kind} still being built at dispose touches nothing of the next session`, async () => {
        const { shim, counts, setFailure, holdBuilds } = await createFixture();
        const open = holdBuilds();
        create(shim, 0);
        shim.dispose();
        await shim.init('#canvas', 1, 1);
        try {
            setFailure(kind);
            open();
            await settled();

            assert.equal(shim.state[table].length, 0);
            assert.equal(shim.takeError(), '');
            assert.equal(counts.get(kind), undefined);
        } finally { shim.dispose(); }
    });
}

test('frameDrawn waits for the GPU to finish the last frame, past a held one to the next that goes out', async () => {
    const { shim, holdBuilds } = await createFixture();
    try {
        const log = recordSubmissions(shim);
        const open = holdBuilds();
        shim.createComputePipeline(0, computeDescriptor);
        const frame = frameBinding(11, 0);
        let drawn = 0;
        const wait = () => shim.frameDrawn().then(() => { drawn++; });

        wait();
        assert.equal(shim.submitFrame(frame, 0, 3, true, true), false);
        shim.submitFrame(new Uint8Array(0), 0, 0, false, false);
        await settled();
        assert.equal(log.finish, null);

        open();
        await settled();
        shim.submitFrame(frame, 0, 3, true, true);
        await settled();
        assert.equal(drawn, 0);
        log.finish();
        await settled();
        assert.equal(drawn, 1);

        wait();
        log.finish();
        await settled();
        assert.equal(drawn, 2);
    } finally { shim.dispose(); }
});

test('dispose rejects who waits for a frame that never went out', async () => {
    const { shim } = await createFixture();
    const waiting = assert.rejects(shim.frameDrawn(), /disposed before a frame was drawn/);
    shim.dispose();
    await waiting;
    assert.equal(shim.state.frameWaiters.length, 0);
});

test('dispose removes all JS roots and ignores late events from the old device', async () => {
    const { shim, counts, listeners } = await createFixture();
    shim.createPipeline(0, renderDescriptor);
    shim.createComputePipeline(0, computeDescriptor);
    shim.createBindGroup(0, '[]', '[]', 'group');

    shim.dispose();
    shim.dispose();
    await Promise.resolve();
    listeners.get('uncapturederror')({ error: { message: 'late error' } });

    for (const value of Object.values(shim.state)) {
        if (Array.isArray(value)) assert.equal(value.length, 0);
        if (value instanceof Map) assert.equal(value.size, 0);
    }
    assert.equal(shim.state.device, null);
    assert.equal(shim.state.context, null);
    assert.equal(shim.state.canvas, null);
    assert.equal(shim.takeError(), '');
    assert.equal(counts.get('destroy'), 1);
    assert.equal(counts.get('unconfigure'), 1);
});

// #300: the shim holds one device and one set of tables per page. A second session would
// overwrite the first's device and tables, and disposing either would destroy the other's.
test('a second init while a session is live is refused and leaves the live session intact', async () => {
    const { shim, counts } = await createFixture();
    try {
        shim.createBindGroup(0, '[]', '[]', 'live');
        const device = shim.state.device;

        await assert.rejects(shim.init('#canvas', 1, 1), /already active/);

        assert.equal(shim.state.device, device);
        assert.equal(shim.state.modules.length, 1);
        assert.equal(shim.state.bindGroups.length, 1);
        assert.equal(shim.state.layoutCache.size, 1);
        assert.equal(counts.get('destroy') ?? 0, 0);
    } finally { shim.dispose(); }
});

test('two inits started together yield one session', async () => {
    const { shim, counts } = await createFixture({ initialize: false });
    try {
        const results = await Promise.allSettled([shim.init('#canvas', 1, 1), shim.init('#canvas', 1, 1)]);

        assert.deepEqual(results.map((result) => result.status), ['fulfilled', 'rejected']);
        assert.match(results[1].reason.message, /already active/);
        assert.notEqual(shim.state.device, null);
        assert.equal(counts.get('destroy') ?? 0, 0);
    } finally { shim.dispose(); }
});

test('a failed init releases the session for the next one', async () => {
    const { shim } = await createFixture({ initialize: false, canvasAvailable: false });
    await assert.rejects(shim.init('#canvas', 1, 1), /No canvas matches selector/);
    const context = { configure: () => {}, unconfigure: () => {} };
    globalThis.document = { querySelector: () => ({ getContext: () => context }) };

    try {
        await shim.init('#canvas', 1, 1);
        assert.notEqual(shim.state.device, null);
    } finally { shim.dispose(); }
});

test('a zero size takes the canvas to 1x1, the size the renderer reports, at init and on resize', async () => {
    const { shim } = await createFixture({ initialize: false });
    const context = { configure: () => {}, unconfigure: () => {} };
    const canvas = { width: 300, height: 150, getContext: () => context };
    globalThis.document = { querySelector: () => canvas };

    try {
        await shim.init('#canvas', 0, 0);
        assert.deepEqual([canvas.width, canvas.height], [1, 1]);
        shim.resize(640, 0);
        assert.deepEqual([canvas.width, canvas.height], [640, 1]);
    } finally { shim.dispose(); }
});

test('a missing adapter releases the session too', async () => {
    const { shim } = await createFixture({ initialize: false });
    const gpu = globalThis.navigator.gpu;
    Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { gpu: { ...gpu, requestAdapter: async () => null } } });
    await assert.rejects(shim.init('#canvas', 1, 1), /no WebGPU adapter/);
    Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { gpu } });

    try {
        await shim.init('#canvas', 1, 1);
        assert.notEqual(shim.state.device, null);
    } finally { shim.dispose(); }
});

test('dispose during a pending init cancels it without touching the session started after', async () => {
    const { shim, counts } = await createFixture({ initialize: false });
    const gpu = globalThis.navigator.gpu;
    let release;
    let entered;
    const gate = new Promise((resolve) => { release = resolve; });
    const requested = new Promise((resolve) => { entered = resolve; });
    // The first init's device request waits until the test lets it through.
    const gated = { ...gpu, requestAdapter: async () => {
        const adapter = await gpu.requestAdapter();
        return { ...adapter, requestDevice: async (descriptor) => { entered(); await gate; return adapter.requestDevice(descriptor); } };
    } };
    Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { gpu: gated } });
    const stale = shim.init('#canvas', 1, 1);
    await requested;
    shim.dispose();

    Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { gpu } });
    await shim.init('#canvas', 1, 1);
    const live = shim.state.device;
    try {
        release();
        await assert.rejects(stale, /disposed while it was initializing/);

        assert.equal(shim.state.device, live);
        assert.equal(shim.state.sessionActive, true);
        // Only the stale init's own device was destroyed.
        assert.equal(counts.get('destroy'), 1);
        await assert.rejects(shim.init('#canvas', 1, 1), /already active/);
    } finally { shim.dispose(); }
});

test('an adapter whose feature probe throws still releases the session', async () => {
    const { shim } = await createFixture({ initialize: false });
    const gpu = globalThis.navigator.gpu;
    Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { gpu: { ...gpu, requestAdapter: async () => ({ features: null }) } } });
    await assert.rejects(shim.init('#canvas', 1, 1));
    Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { gpu } });

    try {
        await shim.init('#canvas', 1, 1);
        assert.notEqual(shim.state.device, null);
    } finally { shim.dispose(); }
});

test('offered indirect-first-instance is requested and reported, and cleared on dispose', async () => {
    const { shim } = await createFixture({ initialize: false });
    const gpu = globalThis.navigator.gpu;
    const adapter = await gpu.requestAdapter();
    let requested = null;
    const offering = (features) => async () => ({
        features: new Set(features),
        requestDevice: async (descriptor) => { requested = descriptor; return adapter.requestDevice(descriptor); },
    });
    try {
        Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { gpu: { ...gpu, requestAdapter: offering(['texture-compression-bc', 'indirect-first-instance']) } } });
        await shim.init('#canvas', 1, 1);
        assert.deepEqual(requested.requiredFeatures, ['texture-compression-bc', 'indirect-first-instance']);
        assert.equal(shim.indirectFirstInstance(), true);
        assert.equal(shim.textureCompression(), 1);
        shim.dispose();
        assert.equal(shim.indirectFirstInstance(), false);

        Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { gpu: { ...gpu, requestAdapter: offering([]) } } });
        await shim.init('#canvas', 1, 1);
        assert.deepEqual(requested.requiredFeatures, []);
        assert.equal(shim.indirectFirstInstance(), false);
    } finally {
        shim.dispose();
        Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { gpu } });
    }
});

test('the sampled-texture limit is requested at what the adapter offers, never past it, and reset on dispose', async () => {
    const { shim } = await createFixture({ initialize: false });
    const gpu = globalThis.navigator.gpu;
    const adapter = await gpu.requestAdapter();
    let requested = null;
    const offer = (limits) => Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { gpu: { ...gpu, requestAdapter: async () => ({
        features: new Set(),
        limits,
        requestDevice: async (descriptor) => { requested = descriptor; return adapter.requestDevice(descriptor); },
    }) } } });
    try {
        offer({ maxSampledTexturesPerShaderStage: 48 });
        await shim.init('#canvas', 1, 1);
        assert.deepEqual(requested.requiredLimits, { maxSampledTexturesPerShaderStage: 48 });
        assert.equal(shim.maxSampledTexturesPerShaderStage(), 48);
        shim.dispose();
        assert.equal(shim.maxSampledTexturesPerShaderStage(), 16);

        // At the default, and on an adapter that reports no limits, nothing is asked for.
        for (const limits of [{ maxSampledTexturesPerShaderStage: 16 }, undefined]) {
            offer(limits);
            await shim.init('#canvas', 1, 1);
            assert.deepEqual(requested.requiredLimits, {});
            assert.equal(shim.maxSampledTexturesPerShaderStage(), 16);
            shim.dispose();
        }
    } finally {
        shim.dispose();
        Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { gpu } });
    }
});

test('dispose then init starts a fresh session with nothing from the old device', async () => {
    const { shim, counts } = await createFixture();
    shim.createPipeline(0, renderDescriptor);
    shim.createBindGroup(0, '[]', '[]', 'old');
    const oldDevice = shim.state.device;
    shim.dispose();

    try {
        await shim.init('#canvas', 1, 1);

        assert.equal(counts.get('destroy'), 1);
        assert.equal(shim.state.pipelines.length, 0);
        assert.equal(shim.state.bindGroups.length, 0);
        assert.equal(shim.state.layoutCache.size, 0);
        assert.notEqual(shim.state.device, null);
        assert.notEqual(shim.state.device, oldDevice);
        // The old device's loss arrives after the new session started and must not be reported
        // as the new session's error.
        await Promise.resolve();
        assert.equal(shim.takeError(), '');
    } finally { shim.dispose(); }
});

for (const [name, options, message] of [
    ['missing canvas', { canvasAvailable: false }, /No canvas matches selector/],
    ['missing WebGPU context', { contextAvailable: false }, /returned null/],
    ['failed canvas configuration', { configureFails: true }, /Canvas configuration failed/],
]) {
    test(`initialization cleans up its new device after ${name}`, async () => {
        const { shim, counts, listeners } = await createFixture({ initialize: false, ...options });

        await assert.rejects(shim.init('#canvas', 1, 1), message);
        await Promise.resolve();
        listeners.get('uncapturederror')({ error: { message: 'late initialization error' } });

        assert.equal(counts.get('destroy'), 1);
        assert.equal(shim.state.device, null);
        assert.equal(shim.state.context, null);
        assert.equal(shim.state.canvas, null);
        assert.equal(shim.state.layoutCache.size, 0);
        assert.equal(shim.takeError(), '');
        shim.dispose();
        assert.equal(counts.get('destroy'), 1);
    });
}
