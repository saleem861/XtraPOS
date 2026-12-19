interface ImportMetaEnv {
  readonly VITE_RELEASE_SERIAL?: string;
}

declare module "*.wasm?url" {
  const url: string;
  export default url;
}
