import '@testing-library/jest-dom/vitest';
import { cleanup } from '@testing-library/react';
import { afterEach, vi } from 'vitest';

// jsdom does not implement scrolling when the router changes pages.
vi.stubGlobal('scrollTo', vi.fn());

afterEach(() => cleanup());
