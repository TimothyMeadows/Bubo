export function fixtureGlb({unlit = false, initialWink = 0.1, initialBodyX = 0,
  finalWink = 0.1, finalBodyX = 0, editDocument} = {}) {
  const arrays = [
    [0, 0, 0, 1, 0, 0, 0, 1, 0],
    [0, 0, 0, 0, 0, 0, 0, -0.4, 0],
    [0, 0.5, 1],
    [initialWink, 0.3, 0.9, 0.8, finalWink, 0.3],
    [initialBodyX, 0, 0, 0.2, 0, 0, finalBodyX, 0, 0]
  ];
  let offset = 0;
  const bufferViews = arrays.map(values => {
    const byteLength = values.length * 4;
    const view = {buffer: 0, byteOffset: offset, byteLength};
    offset += byteLength;
    return view;
  });
  const data = {
    asset: {version: '2.0'}, scene: 0, scenes: [{nodes: [0, 1]}],
    nodes: [{name: 'Face', mesh: 0}, {name: 'Body'}],
    buffers: [{byteLength: offset}], bufferViews,
    accessors: [
      {bufferView: 0, componentType: 5126, count: 3, type: 'VEC3', min: [0, 0, 0], max: [1, 1, 0]},
      {bufferView: 1, componentType: 5126, count: 3, type: 'VEC3', min: [0, -0.4, 0], max: [0, 0, 0]},
      {bufferView: 2, componentType: 5126, count: 3, type: 'SCALAR', min: [0], max: [1]},
      {bufferView: 3, componentType: 5126, count: 6, type: 'SCALAR'},
      {bufferView: 4, componentType: 5126, count: 3, type: 'VEC3'}
    ],
    meshes: [{
      extras: {targetNames: ['wink.L', 'bodyCorrective']}, weights: [0.1, 0.3],
      primitives: Array.from({length: 2}, () => ({attributes: {POSITION: 0}, targets: [{POSITION: 1}, {POSITION: 1}]}))
    }],
    animations: [
      {name: 'PerformanceFace', channels: [{sampler: 0, target: {node: 0, path: 'weights'}}], samplers: [{input: 2, output: 3}]},
      {name: 'BodyIdle', channels: [{sampler: 0, target: {node: 1, path: 'translation'}}], samplers: [{input: 2, output: 4}]}
    ]
  };
  if (unlit) {
    data.extensionsUsed = ['KHR_materials_unlit'];
    data.materials = [{extensions: {KHR_materials_unlit: {}}, pbrMetallicRoughness: {baseColorFactor: [0.16, 0.52, 0.88, 1]}}];
    for (const primitive of data.meshes[0].primitives) primitive.material = 0;
  }
  editDocument?.(data);
  const json = new TextEncoder().encode(JSON.stringify(data));
  const padding = (4 - json.length % 4) % 4;
  const bytes = new Uint8Array(28 + json.length + padding + offset);
  const view = new DataView(bytes.buffer);
  view.setUint32(0, 0x46546c67, true);
  view.setUint32(4, 2, true);
  view.setUint32(8, bytes.length, true);
  view.setUint32(12, json.length + padding, true);
  view.setUint32(16, 0x4e4f534a, true);
  bytes.set(json, 20);
  bytes.fill(0x20, 20 + json.length, 20 + json.length + padding);
  let block = 20 + json.length + padding;
  view.setUint32(block, offset, true);
  view.setUint32(block + 4, 0x004e4942, true);
  block += 8;
  for (const array of arrays) for (const value of array) {
    view.setFloat32(block, value, true);
    block += 4;
  }
  return bytes.buffer;
}
