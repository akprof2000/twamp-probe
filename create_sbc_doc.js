import fs from "node:fs";
import path from "node:path";
import {
  AlignmentType,
  Document,
  Footer,
  FootnoteReferenceRun,
  Header,
  HeadingLevel,
  ImportedXmlComponent,
  LevelFormat,
  Packer,
  PageNumber,
  Paragraph,
  ShadingType,
  Table,
  TableCell,
  TableRow,
  TextRun,
  WidthType,
  convertInchesToTwip,
} from "docx";

const outputPath = process.argv[2];
if (!outputPath) {
  throw new Error("Usage: node create.js /absolute/path/output.docx");
}

const T = String.raw;
const docTitle = T`Выбор одноплатного компьютера для TWAMP-пробы на 20 000 одновременных сессий`;

const palette = {
  dark: "263238",
  primary: "37474F",
  light: "78909C",
  border: "D8E0E3",
  fill: "EEF3F6",
};

const font = {
  ascii: "Times New Roman",
  hAnsi: "Times New Roman",
  cs: "Times New Roman",
  eastAsia: "SimSun",
};

const run = (text, options = {}) => new TextRun({ text, font, size: 24, ...options });

const para = (children, options = {}) =>
  new Paragraph({
    spacing: { after: 160, line: 300 },
    ...options,
    children: Array.isArray(children) ? children : [children],
  });

const p = (text) => para(run(text), { indent: { firstLine: convertInchesToTwip(0.33) } });

const bullet = (text) =>
  para(run(text), {
    numbering: { reference: "bullets", level: 0 },
    indent: { left: convertInchesToTwip(0.4) },
  });

const heading = (text, level = 1) =>
  para(run(text, { bold: true, size: level === 1 ? 30 : 26, color: palette.dark }), {
    heading: level === 1 ? HeadingLevel.HEADING_1 : HeadingLevel.HEADING_2,
    spacing: { before: 240, after: 120 },
  });

const cell = (children, options = {}) =>
  new TableCell({
    children: Array.isArray(children) ? children : [children],
    margins: { top: 100, bottom: 100, left: 100, right: 100 },
    ...options,
  });

const xmlEscape = (value) =>
  String(value)
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");

const toc = (entries) => {
  const cached = entries
    .map(({ title, level, page }) => {
      const indent = Math.max(0, level - 1) * 360;
      return `<w:p>
        <w:pPr>
          <w:pStyle w:val="TOC${level}"/>
          <w:tabs><w:tab w:val="right" w:leader="dot" w:pos="9000"/></w:tabs>
          <w:ind w:left="${indent}"/>
        </w:pPr>
        <w:r><w:t>${xmlEscape(title)}</w:t></w:r>
        <w:r><w:tab/></w:r>
        <w:r><w:t>${xmlEscape(page)}</w:t></w:r>
      </w:p>`;
    })
    .join("");

  return ImportedXmlComponent.fromXmlString(`<w:sdt xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
    <w:sdtPr><w:alias w:val="Оглавление"/></w:sdtPr>
    <w:sdtContent>
      <w:p>
        <w:r>
          <w:fldChar w:fldCharType="begin" w:dirty="true"/>
          <w:instrText xml:space="preserve"> TOC \\o &quot;1-2&quot; \\h \\z \\u </w:instrText>
          <w:fldChar w:fldCharType="separate"/>
        </w:r>
      </w:p>
      ${cached}
      <w:p><w:r><w:fldChar w:fldCharType="end"/></w:r></w:p>
    </w:sdtContent>
  </w:sdt>`).root[0];
};

// ---------- Сравнительная таблица ----------
const widths = [1700, 2100, 1500, 1700, 2026];
const cellPara = (text, options = {}) => para(run(text, { size: 20, ...options }), { spacing: { after: 60, line: 240 } });

const headCell = (text, i) =>
  cell(cellPara(text, { bold: true }), {
    shading: { type: ShadingType.CLEAR, fill: palette.fill },
    width: { size: widths[i], type: WidthType.DXA },
  });

const bodyCell = (text, i) =>
  cell(cellPara(text), {
    width: { size: widths[i], type: WidthType.DXA },
  });

const tableRow = (values, isHeader = false) =>
  new TableRow({
    children: values.map((v, i) => (isHeader ? headCell(v, i) : bodyCell(v, i))),
  });

const modelsTable = new Table({
  width: { size: widths.reduce((a, b) => a + b, 0), type: WidthType.DXA },
  columnWidths: widths,
  rows: [
    tableRow(["Модель", "CPU / RAM", "Сеть", "Цена (дек. 2026)", "Комментарий"], true),
    tableRow([
      "Orange Pi 5 Plus (8 ГБ)",
      "RK3588: 4×Cortex-A76 2,4 ГГц + 4×A55, 8 ГБ LPDDR4X",
      "2 × 2.5GbE",
      "≈ 30 000–34 500 ₽",
      "Рекомендуемый вариант: запас по CPU для 20k сессий",
    ]),
    tableRow([
      "NanoPi R6S (8 ГБ)",
      "RK3588S: 4×A76 + 4×A55, 8 ГБ LPDDR4X",
      "2 × 2.5GbE + 1 × 1GbE",
      "$230 (офиц. магазин); ≈ 25 000–30 000 ₽ на маркетплейсах",
      "Компактный, металлический корпус, третий порт под управление",
    ]),
    tableRow([
      "NanoPi R5S LTS (4 ГБ)",
      "RK3568: 4×Cortex-A55 2,0 ГГц, 4 ГБ",
      "2 × 2.5GbE + 1 × 1GbE",
      "≈ 16 800–24 000 ₽",
      "Бюджетно; 20k сессий потянет впритык при интервале ≥ 1 с",
    ]),
    tableRow([
      "NanoPi R28S (1 ГБ)",
      "4×Cortex-A53, 1 ГБ",
      "2 × 1GbE",
      "≈ 3 000–4 000 ₽",
      "Не подходит для 20k сессий — мало RAM и CPU",
    ]),
    tableRow([
      "Мини-ПК Intel N100 (не SBC)",
      "4× E-core 3,4 ГГц, 8–16 ГБ DDR4/DDR5",
      "2–4 × 2.5GbE (Intel i226-V)",
      "≈ 15 000–25 000 ₽ (оценка)",
      "Гарантированный аппаратный timestamping; вариант для интервалов < 100 мс",
    ]),
  ],
});

// ---------- Тело документа ----------
const children = [
  para(run(docTitle, { bold: true, size: 36, color: palette.dark }), {
    heading: HeadingLevel.TITLE,
    alignment: AlignmentType.CENTER,
    spacing: { after: 240 },
  }),
  para(run(T`Материалы к проекту twamp-probe — cloud. Дата: 1 декабря 2026 г.`, { italics: true, color: palette.light }), {
    alignment: AlignmentType.CENTER,
    spacing: { after: 360 },
  }),

  heading(T`Оглавление`),
  para(run(T`Щёлкните правой кнопкой по оглавлению и выберите "Обновить поле", чтобы обновить номера страниц.`, { italics: true, color: palette.light })),
  toc([
    { title: T`1. Оценка нагрузки`, level: 1, page: 2 },
    { title: T`2. Требования к аппаратной платформе`, level: 1, page: 2 },
    { title: T`3. Сравнение моделей и стоимость`, level: 1, page: 3 },
    { title: T`4. Итоговая рекомендация`, level: 1, page: 4 },
    { title: T`5. Технические замечания по настройке`, level: 1, page: 4 },
    { title: T`6. Примечание о ценах`, level: 1, page: 5 },
  ]),

  heading(T`1. Оценка нагрузки`),
  p(T`TWAMP-проба с 20 000 одновременных сессий при типовом интервале замера 1 секунда генерирует около 20 000 UDP-пакетов в секунду. При размере пакета ~200 байт это всего 30–40 Мбит/с полезного трафика, то есть пропускная способность сетевых портов не является узким местом.`),
  p(T`Реальная нагрузка ложится на CPU и оперативную память: 20 000 открытых UDP-сокетов, столько же таймеров отправки и приёма, а также вычисление временных меток для каждого пакета. При этом программная штамповка времени (software timestamping) на слабом процессоре вносит джиттер, который напрямую искажает измеряемую задержку.`),

  heading(T`2. Требования к аппаратной платформе`),
  bullet(T`CPU: желательно 8 ядер (big.LITTLE подходит — измерительные потоки прибиваются к производительным ядрам Cortex-A76);`),
  bullet(T`RAM: не менее 8 ГБ — состояние сессий, буферы сокетов и ОС;`),
  bullet(T`два независимых Ethernet-контроллера на PCIe/RGMII (не USB-Ethernet — лишний джиттер и точка отказа);`),
  bullet(T`накопитель eMMC или NVMe (microSD не рекомендуется для круглосуточной записи логов);`),
  bullet(T`пассивное или тихое активное охлаждение для стационарной работы;`),
  bullet(T`поддержка аппаратных временных меток (IEEE 1588/PTP) на уровне NIC — желательна, проверяется командой ethtool -T на конкретном образе Linux.`),

  heading(T`3. Сравнение моделей и стоимость`),
  para([
    run(T`Цены приведены по состоянию на конец ноября — начало декабря 2026 года. Из-за дефицита памяти цены на одноплатные компьютеры в 2026 году заметно выросли`),
    new FootnoteReferenceRun(1),
    run(T`. Актуальные предложения: Orange Pi 5 Plus 8 ГБ — около 30 500 ₽ на Яндекс Маркете`),
    new FootnoteReferenceRun(2),
    run(T`; NanoPi R6S — $230 в официальном магазине FriendlyELEC без учёта доставки`),
    new FootnoteReferenceRun(3),
    run(T`; NanoPi R5S LTS 4 ГБ с корпусом — 18 275 ₽ на Ozon`),
    new FootnoteReferenceRun(4),
    run(T`.`),
  ]),
  para(run(""), { spacing: { after: 80 } }),
  modelsTable,
  para(run(T`Raspberry Pi 5 в список не включён: у него один Ethernet-порт, а второй пришлось бы подключать через USB, что недопустимо для измерительной пробы.`, { italics: true }), { spacing: { before: 160 } }),

  heading(T`4. Итоговая рекомендация`),
  para([
    run(T`Основной вариант — `),
    run(T`Orange Pi 5 Plus 8 ГБ`, { bold: true }),
    run(T` (≈ 30 000–34 500 ₽ за плату; плюс блок питания 5 В/4 А и корпус с радиатором ≈ 2 000–3 000 ₽). Восьмиядерный RK3588 даёт запас производительности для 20 000 сессий с интервалом до 1 с, два порта 2.5GbE позволяют разнести измерительный и управляющий трафик.`),
  ]),
  para([
    run(T`Альтернатива для стационарного узла — `),
    run(T`NanoPi R6S`, { bold: true }),
    run(T`: тот же класс CPU, металлический корпус с пассивным охлаждением и третий гигабитный порт, который удобно выделить под управление.`),
  ]),
  para([
    run(T`Если интервалы замеров короче 100 мс (нагрузка 200k+ pps) или требуется точность меток лучше 10–20 мкс, целесообразнее взять `),
    run(T`мини-ПК на Intel N100 с портами i226-V`, { bold: true }),
    run(T`: у сетевых контроллеров Intel гарантированная поддержка аппаратного timestamping в mainline-ядре Linux.`),
  ]),

  heading(T`5. Технические замечания по настройке`),
  bullet(T`Проверить поддержку аппаратных меток: ethtool -T eth0 (ищите hardware-transmit / hardware-receive). У Rockchip GMAC поддержка PTP зависит от версии ядра и драйвера;`),
  bullet(T`увеличить лимиты: net.core.rmem_max / wmem_max, net.ipv4.udp_mem, ulimit -n (число файловых дескрипторов) — под 20k+ сокетов;`),
  bullet(T`прибить IRQ сетевых контроллеров и измерительный процесс к ядрам Cortex-A76 (sched_setaffinity, /proc/irq/*/smp_affinity);`),
  bullet(T`разнести функции по портам: один порт — только измерительный TWAMP-трафик, второй — управление и отправка результатов в облако, чтобы management-трафик не вносил джиттер в замеры;`),
  bullet(T`для one-way задержек синхронизировать часы: chrony/ntpd, при наличии поддержки — PTP (linuxptp);`),
  bullet(T`ОС: Ubuntu/Debian или FriendlyWrt (для NanoPi), ядро не старше 6.x для актуальных драйверов Ethernet.`),

  heading(T`6. Примечание о ценах`),
  p(T`Все цены ориентировочные и приведены для справки на дату составления документа (1 декабря 2026 г.). В 2026 году из-за дефицита микросхем памяти розничные цены на одноплатные компьютеры выросли в 1,5–3 раза относительно стартовых, доступность отдельных моделей нестабильна. Перед закупкой уточняйте цены и наличие у продавцов; при заказе из-за рубежа учитывайте доставку и пошлины.`),
];

const doc = new Document({
  features: { updateFields: true },
  numbering: {
    config: [
      {
        reference: "bullets",
        levels: [
          {
            level: 0,
            format: LevelFormat.BULLET,
            text: "•",
            alignment: AlignmentType.LEFT,
            style: { paragraph: { indent: { left: convertInchesToTwip(0.4), hanging: convertInchesToTwip(0.25) } } },
          },
        ],
      },
    ],
  },
  footnotes: {
    1: { children: [para(run(T`Сравнение цен на SBC в 2024 и 2026 годах — cnx-software.ru, 29.04.2026: https://cnx-software.ru/2026/04/29/kakaya-raznicza-za-dva-goda-sravnenie-czen-na-sbc-v-2024-i-2026/`, { size: 18 }))] },
    2: { children: [para(run(T`Яндекс Маркет, «Orange Pi 5 Plus, 8G RAM, 64G ROM» — 30 488 ₽ (выдача на 15.11.2026): https://market.yandex.ru/search?text=Orange%20pi%205%20plus`, { size: 18 }))] },
    3: { children: [para(run(T`FriendlyELEC, официальная страница NanoPi R6S — $230 (без доставки и пошлин): https://www.friendlyelec.com/index.php?route=product/product&product_id=289`, { size: 18 }))] },
    4: { children: [para(run(T`Ozon, «NanoPi R5S LTS 4 Гб ОЗУ 64 Гб eMMC с металлическим корпусом» — 18 275 ₽: https://www.ozon.ru/product/5486981402/`, { size: 18 }))] },
  },
  sections: [
    {
      properties: {
        page: {
          margin: { top: 1440, bottom: 1440, left: 1440, right: 1440 },
        },
      },
      headers: {
        default: new Header({
          children: [
            para(run(T`TWAMP-проба: выбор аппаратной платформы`, { bold: true, color: palette.primary }), {
              alignment: AlignmentType.CENTER,
            }),
          ],
        }),
      },
      footers: {
        default: new Footer({
          children: [
            para(new TextRun({ children: [PageNumber.CURRENT] }), {
              alignment: AlignmentType.CENTER,
            }),
          ],
        }),
      },
      children,
    },
  ],
});

const buffer = await Packer.toBuffer(doc);
fs.writeFileSync(outputPath, buffer);
