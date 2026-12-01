const repo = 'https://github.com/mosaic-device/mosaic'

// A page on this site, under the base path it's published at (/mosaic/ on
// GitHub Pages).
const page = (path: string) =>
  `${import.meta.env.BASE_URL.replace(/\/$/, '')}/${path}`

export const links = {
  home: page(''),
  github: repo,
  docs: page('docs/'),
  build: page('build/'),
  selfHosting: page('docs/'),
}

// A folder in the repository, on the main branch.
export const source = (path: string) => `${repo}/tree/main/${path}`
