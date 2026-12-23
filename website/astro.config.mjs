import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';
import remarkMath from 'remark-math';
import rehypeKatex from 'rehype-katex';

export default defineConfig({
  site: 'https://phystools.github.io',
  base: '/swordunlock',
  markdown: {
    remarkPlugins: [remarkMath],
    rehypePlugins: [rehypeKatex],
  },
  integrations: [
    starlight({
      title: 'SwordUnlock',
      description:
        'Pure-USB dual-hand Pimax Sword hardware unlock, open-source 16-channel ATtiny1617 finger-tracking firmware (CAP1617v1), Windows GUI installer & 3D viewer, and native SteamVR OpenVR / OpenXR drivers',
      logo: {
        light: './src/assets/swordunlock-lockup-light.svg',
        dark: './src/assets/swordunlock-lockup-dark.svg',
        replacesTitle: true,
        alt: 'phystools | SwordUnlock',
      },
      favicon: '/favicon.svg',
      social: [
        { icon: 'github', label: 'GitHub', href: 'https://github.com/phystools/swordunlock' },
      ],
      editLink: {
        baseUrl: 'https://github.com/phystools/swordunlock/edit/main/website/',
      },
      customCss: ['./src/styles/custom.css'],
      head: [
        { tag: 'link', attrs: { rel: 'preconnect', href: 'https://fonts.googleapis.com' } },
        { tag: 'link', attrs: { rel: 'preconnect', href: 'https://fonts.gstatic.com', crossorigin: '' } },
        {
          tag: 'link',
          attrs: {
            rel: 'stylesheet',
            href: 'https://fonts.googleapis.com/css2?family=Roboto:wght@400;500;700&family=Roboto+Mono:wght@400;500;700&display=swap',
          },
        },
        {
          tag: 'link',
          attrs: {
            rel: 'stylesheet',
            href: 'https://cdn.jsdelivr.net/npm/katex@0.16.11/dist/katex.min.css',
          },
        },
        {
          tag: 'script',
          attrs: { type: 'module', src: '/swordunlock/enhance.js' },
        },
      ],
      sidebar: [
        {
          label: 'Start Here',
          collapsed: false,
          items: [
            { label: 'Overview', link: '/' },
            { label: 'How We Got Here', link: '/story/how-we-got-here/' },
            { label: 'Windows App, 3D Viewer & VR Drivers', link: '/guides/app-and-vr-drivers/' },
            { label: 'Manual Setup & Flashing', link: '/guides/manual-setup/' },
            { label: 'Live Visualizer & Telemetry', link: '/guides/visualizer-and-telemetry/' },
          ],
        },
        {
          label: 'Hardware & Discovery',
          collapsed: false,
          items: [
            { label: '8-Chip Board Architecture', link: '/hardware/board-architecture/' },
            { label: 'FPGA & Bus X-Ray (95/95 Balls)', link: '/story/fpga-and-bus-xray/' },
            { label: 'ATtiny1617 & nRF52832 Discovery', link: '/hardware/attiny1617-discovery/' },
            { label: 'Safety, Li-Po Guard & Recovery', link: '/hardware/safety-and-recovery/' },
          ],
        },
        {
          label: 'Open-Source Firmware',
          collapsed: false,
          items: [
            { label: 'CAP1617v1 Capsense Firmware', link: '/firmware/cap1617-capsense/' },
            { label: 'Building From Source', link: '/firmware/building-from-source/' },
            { label: 'License (MITNC-1.0)', link: '/license/' },
          ],
        },
        { label: 'GitHub Repository ↗', link: 'https://github.com/phystools/swordunlock' },
        { label: 'phystools Portal ↗', link: 'https://phystools.github.io/' },
      ],
    }),
  ],
});
