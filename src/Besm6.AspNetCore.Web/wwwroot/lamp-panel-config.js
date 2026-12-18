(() => {
  'use strict';
  // Only registers backed by emulator snapshots. No physical lamp/TEZ map.
  const source = (snapshot, ...path) => ({ snapshot, path, radix: 10 });
  const register = (id, label, bank, bits, field, radix = 8, extra = {}) => ({
    id, label, bank, bits, source: { ...source('registers', field), radix }, ...extra
  });
  const mapped = (id, label, bank, bits, name, extra = {}) => ({
    id, label, bank, bits, source: source('detail', 'registers'), register: name, ...extra
  });
  const numberFields = [
    { from: 48, to: 48, label: 'Sign of exponent' },
    { from: 42, to: 47, label: 'Exponent (bits 47–42)' },
    { from: 41, to: 41, label: 'Sign of mantissa' },
    { from: 1, to: 40, label: 'Mantissa (bits 40–1)' }
  ];
  const lowPartFields = [{ from: 1, to: 48, label: 'Low-order part of the result' }];
  const instructionFields = [
    { from: 48, to: 25, label: 'Left instruction (bits 48–25)' },
    { from: 24, to: 1, label: 'Right instruction (bits 24–1)' }
  ];
  const addressFields = [{ from: 1, to: 15, label: 'Word address (bits 15–1)' }];
  const modeFields = [
    { from: 1, to: 1, label: 'Normalization disabled' },
    { from: 2, to: 2, label: 'Rounding disabled' },
    { from: 3, to: 3, label: 'Logical operation group' },
    { from: 4, to: 4, label: 'Multiplication group' },
    { from: 5, to: 5, label: 'Addition group' },
    { from: 6, to: 6, label: 'Overflow interrupt disabled' }
  ];
  const controlFields = [
    { from: 1, to: 1, label: 'Assignment blocked' },
    { from: 2, to: 2, label: 'Protection blocked' },
    { from: 3, to: 3, label: 'Stop on internal interrupt' },
    { from: 4, to: 4, label: 'Stop on control interrupt' },
    { from: 5, to: 5, label: 'Match write address' },
    { from: 11, to: 11, label: 'External interrupts blocked' },
    { from: 12, to: 12, label: 'Automatic B mode' }
  ];
  const pageGroup = (index, label) => ({
    id: label, label, bank: 'page', bits: 36, source: source('detail', 'registers'),
    groupRegisters: Array.from({ length: 4 }, (_, field) => `RP${index * 4 + field}`),
    fieldBits: 9,
    role: 'page assignment group',
    description: 'Page assignment group: four page fields'
  });
  const config = {
    version: 5,
    placement: 'conditional-register-map',
    racks: [
      { id: 'brus', title: 'BRUS', description: 'Fast buffer registers and communication (BRUS)' },
      { id: 'uu', title: 'UU', description: 'Control unit (UU)' },
      { id: 'au', title: 'AU', column: 'au-uvu', description: 'Arithmetic unit (AU)' },
      { id: 'uvu', title: 'UVU', column: 'au-uvu', description: 'External device control unit (UVU)' }
    ],
    banks: [
      { id: 'protection', rack: 'brus', tier: 1, title: 'Operand protection — RZ',
        help: 'Four groups of 8 page-protection bits; 1 means the page is protected' },
      { id: 'page', rack: 'brus', tier: 1, title: 'Page assignment — RP',
        help: 'Eight groups of four page fields: mathematical page to physical page' },
      { id: 'read', rack: 'brus', tier: 2, line: 'upper', title: 'BRCh — arithmetic operand buffers',
        help: 'Four number buffers linked to the four BAK lanes; 48 data bits and correction bits 49/50' },
      { id: 'instruction', rack: 'brus', tier: 2, line: 'lower', title: 'BRS — instruction word buffers',
        help: 'Four instruction words (eight instructions) and four BAS word-address buffers; 48 data bits and 49/50' },
      { id: 'write', rack: 'brus', tier: 3, title: 'BRZ — write result buffers',
        help: 'Eight write result buffers and eight BAZ write-address buffers; 48 data bits and correction bits 49/50' },
      { id: 'interrupts', rack: 'brus', tier: 4, title: 'Interrupts — RGPr and RI',
        help: 'RGPr — main interrupt request register; RI — main interrupt mask register' },
      { id: 'peripheral', rack: 'uvu', tier: 1, title: 'Peripheral interrupts — UVU (RSP and MSP)',
        help: 'RSP — peripheral interrupt request register; MSP — peripheral interrupt mask register' },
      { id: 'control', rack: 'uu', tier: 1, title: 'Supervisor control — M17',
        help: 'M17: assignment and protection locks, stops, external interrupts and Automatic B mode' },
      { id: 'index', rack: 'uu', tier: 2, title: 'Index registers — M1–M15',
        help: 'Address modifiers; M15 is the stack pointer' },
      { id: 'supervisor', rack: 'uu', tier: 3, title: 'Special registers — M16, M23, M26–M29',
        help: 'M16 is an alias of C; M23 saves mode/flags; M26 and M27 return addresses; M28/M29 comparison' },
      { id: 'cpu', rack: 'uu', tier: 4, title: 'Main registers',
        help: 'SchAK (K) — word address counter; R — mode register; C — address change; M0 — logic zero' },
      { id: 'arithmetic', rack: 'au', tier: 3, title: 'Arithmetic registers — SM and RMR',
        help: 'SM (A) — 48-bit accumulator; RMR (Y) — 48-bit low-order part of the result' },
      { id: 'commands', rack: 'au', tier: 2, title: 'Arithmetic command buffer — BAK',
        help: 'Four BAK lanes; each lane corresponds to one BRCh number buffer' }
    ],
    registers: [
      { id: 'RZ', label: 'РЗ', bank: 'protection', bits: 32, source: source('detail', 'operandProtection'),
        role: 'operand protection', description: 'RZ — operand protection register',
        fields: [{ from: 1, to: 32, label: 'Page protection bit' }] },
      ...Array.from({ length: 4 }, (_, i) => mapped(`РЗ${i}`, `РЗ${i}`, 'protection', 8, `RZ${i}`,
        { role: 'protection group', description: 'RZ group of eight page-protection bits',
          fields: [{ from: 1, to: 8, label: 'Page protection bit' }] })),
      ...Array.from({ length: 8 }, (_, i) => pageGroup(i, `РП${i}`)),
      { id: 'INTERRUPTS', label: 'РГПр', bank: 'interrupts', bits: 48, source: source('detail', 'registers'), register: 'РГПр',
        role: 'interrupt requests', description: 'RGPr — main interrupt request register' },
      mapped('РИ', 'РИ', 'interrupts', 48, 'РИ',
        { role: 'interrupt mask', description: 'RI — main interrupt mask register' }),
      mapped('РСП', 'РСП', 'peripheral', 24, 'РСП',
        { role: 'peripheral requests', description: 'RSP — peripheral interrupt request register of UVU' }),
      mapped('МСП', 'МСП', 'peripheral', 24, 'МСП',
        { role: 'peripheral mask', description: 'MSP — peripheral interrupt mask register of UVU' }),
      { id: 'CONTROL', label: 'УУ', bank: 'control', bits: 15, source: source('detail', 'registers'), register: 'M17',
        role: 'control flags', description: 'M17 — control unit register', fields: controlFields },
      ...Array.from({ length: 15 }, (_, i) => ({ id: `M${i + 1}`, bank: 'index', bits: 15,
        source: { ...source('registers', 'm', i + 1), radix: 8 },
        role: 'index register',
        description: i + 1 === 15 ? 'M15 — index register and stack pointer' : `M${i + 1} — index register (address modifier)` })),
      mapped('M16', 'M16', 'supervisor', 15, 'M16',
        { role: 'C alias', description: 'M16 — alias of register C (address change)' }),
      mapped('M23', 'M23', 'supervisor', 15, 'M23',
        { role: 'saved flags', description: 'M23 — saved flags and mode on interrupt/extracode entry' }),
      mapped('M26', 'M26', 'supervisor', 15, 'M26',
        { role: 'extracode return', description: 'M26 — return address after an extracode' }),
      mapped('M27', 'M27', 'supervisor', 15, 'M27',
        { role: 'interrupt return', description: 'M27 — return address after an interrupt' }),
      mapped('M28', 'M28', 'supervisor', 16, 'M28',
        { role: 'instruction compare', description: 'M28 — instruction address comparison register (write-only)' }),
      mapped('M29', 'M29', 'supervisor', 16, 'M29',
        { role: 'operand compare', description: 'M29 — operand address comparison register (write-only)' }),
      register('K', 'СчАК (K)', 'cpu', 15, 'k', 8,
        { role: 'instruction counter', description: 'SchAK (K) — instruction word address counter' }),
      register('R', 'R', 'cpu', 6, 'r', 8,
        { role: 'mode register', description: 'R — mode and lock register', fields: modeFields }),
      register('C', 'C', 'cpu', 15, 'c', 8,
        { role: 'address change', description: 'C — one-shot instruction address change register' }),
      { id: 'M0', bank: 'cpu', bits: 15, source: { ...source('registers', 'm', 0), radix: 8 },
        role: 'logic zero', description: 'M0 — logic zero index register (no address modification)' },
      register('A', 'СМ (A)', 'arithmetic', 48, 'a', 16,
        { role: 'accumulator', description: 'SM (A) — 48-bit accumulator', fields: numberFields }),
      register('Y', 'Y (РМР)', 'arithmetic', 48, 'y', 16,
        { role: 'low-order part', description: 'RMR (Y) — 48-bit low-order part of the result', fields: lowPartFields }),
      ...Array.from({ length: 4 }, (_, i) => ({
        id: `БАК[${i}]`, bank: 'commands', bits: 24,
        source: source('detail', 'arithmeticCommands', i),
        role: 'arithmetic command', description: `BAK lane ${i} — arithmetic command buffer`
      }))
    ],
    buffers: [
      { bank: 'read', prefix: 'БРЧ', count: 4, requireRawWord: true,
        role: 'number buffer',
        description: 'BRCh slot — 48-bit arithmetic operand buffer with correction bits 49/50' },
      { bank: 'instruction', prefix: 'БРС', count: 4, addressBits: 15, addressPrefix: 'БАС',
        addressName: 'БАС/БРС (MRU)',
        role: 'instruction word',
        description: 'BRS slot — instruction word: bits 48–25 left, bits 24–1 right; correction bits 49/50',
        fields: instructionFields,
        addressRole: 'word address',
        addressDescription: 'BAS slot — 15-bit instruction word address buffer' },
      { bank: 'write', prefix: 'БРЗ', count: 8, addressBits: 15, addressPrefix: 'БАЗ',
        addressName: 'БАЗ/БРЗ (MRU)',
        role: 'write buffer',
        description: 'BRZ slot — 48-bit write result with correction bits 49/50',
        addressRole: 'write address',
        addressDescription: 'BAZ slot — 15-bit write address buffer' }
    ],
    glossary: [
      { term: 'БРЧ', en: 'BRCh', key: 'BRCh — four arithmetic operand (number) buffers, 48 + 2 bits' },
      { term: 'БРС', en: 'BRS', key: 'BRS — four instruction word buffers (eight instructions), 48 + 2 bits' },
      { term: 'БАС', en: 'BAS', key: 'BAS — four instruction word address buffers, 15 bits' },
      { term: 'БРЗ', en: 'BRZ', key: 'BRZ — eight write result buffers, 48 + 2 bits' },
      { term: 'БАЗ', en: 'BAZ', key: 'BAZ — eight write address buffers, 15 bits' },
      { term: 'БАК', en: 'BAK', key: 'BAK — four arithmetic command buffer lanes linked to BRCh' },
      { term: 'РЗ', en: 'RZ', key: 'RZ — operand page protection mask (4 groups × 8 bits)' },
      { term: 'РП', en: 'RP', key: 'RP — page assignment fields (32 mathematical pages)' },
      { term: 'СчАК', en: 'SchAK', key: 'SchAK (K) — instruction word address counter' },
      { term: 'СМ', en: 'SM', key: 'SM (A) — 48-bit accumulator' },
      { term: 'РМР', en: 'RMR', key: 'RMR (Y) — 48-bit low-order part of the result' },
      { term: 'РГПр', en: 'RGPr', key: 'RGPr — main interrupt request register' },
      { term: 'РИ', en: 'RI', key: 'RI — main interrupt mask register' },
      { term: 'РСП', en: 'RSP', key: 'RSP — peripheral interrupt request register of UVU' },
      { term: 'МСП', en: 'MSP', key: 'MSP — peripheral interrupt mask register of UVU' }
    ]
  };
  const freeze = value => {
    if (value && typeof value === 'object') {
      for (const child of Object.values(value)) freeze(child);
      Object.freeze(value);
    }
    return value;
  };
  window.Besm6LampPanelConfig = freeze(config);
})();
