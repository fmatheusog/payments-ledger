// Read the local build artifact and emit only types. The app owns its HTTP transport.
export default {
  input: '../../../src/Api/obj/openapi/Debug/Api.json',
  output: { path: '../../src/api/generated', entryFile: false },
  plugins: ['@hey-api/typescript'],
}
