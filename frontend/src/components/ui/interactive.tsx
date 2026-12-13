"use client";

import type { ComponentProps, ReactElement, ReactNode } from "react";
import * as Menu from "@radix-ui/react-dropdown-menu";
import * as Modal from "@radix-ui/react-dialog";
import * as Tab from "@radix-ui/react-tabs";
import * as Tip from "@radix-ui/react-tooltip";
import { Check, X } from "lucide-react";
import { Button, IconButton } from "./primitives";

export function DropdownMenu({ trigger, label, value, onValueChange, items }: {
  trigger: ReactElement;
  label: string;
  value: string;
  onValueChange: (value: string) => void;
  items: readonly { label: string; value: string }[];
}) {
  return <Menu.Root>
    <Menu.Trigger asChild>{trigger}</Menu.Trigger>
    <Menu.Portal>
      <Menu.Content className="dropdown" align="end" sideOffset={8} aria-label={label}>
        <Menu.RadioGroup value={value} onValueChange={onValueChange}>
          {items.map(item => <Menu.RadioItem className="menu-item" key={item.value} value={item.value}>
            {item.label}<Menu.ItemIndicator><Check size={16} aria-hidden /></Menu.ItemIndicator>
          </Menu.RadioItem>)}
        </Menu.RadioGroup>
      </Menu.Content>
    </Menu.Portal>
  </Menu.Root>;
}

export function Tabs({ label, defaultValue, value, onValueChange, items }: {
  label: string;
  defaultValue?: string;
  value?: string;
  onValueChange?: (value: string) => void;
  items: readonly { label: string; value: string; content: ReactNode }[];
}) {
  return <Tab.Root defaultValue={defaultValue} value={value} onValueChange={onValueChange}>
    <Tab.List className="tab-list" aria-label={label}>
      {items.map(item => <Tab.Trigger className="tab" value={item.value} key={item.value}>{item.label}</Tab.Trigger>)}
    </Tab.List>
    {items.map(item => <Tab.Content value={item.value} key={item.value}>{item.content}</Tab.Content>)}
  </Tab.Root>;
}

export function Dialog({ trigger, title, description, children, wide = false }: {
  trigger: ReactElement; title: string; description: string; children?: ReactNode; wide?: boolean;
}) {
  return <Modal.Root>
    <Modal.Trigger asChild>{trigger}</Modal.Trigger>
    <Modal.Portal>
      <Modal.Overlay className="dialog-overlay" />
      <Modal.Content className={wide ? "dialog dialog-wide" : "dialog"}>
        <div className="row-between">
          <Modal.Title>{title}</Modal.Title>
          <Modal.Close asChild><IconButton label="Закрыть"><X size={18} aria-hidden /></IconButton></Modal.Close>
        </div>
        <Modal.Description className="muted">{description}</Modal.Description>
        {children}
      </Modal.Content>
    </Modal.Portal>
  </Modal.Root>;
}

// closeOnConfirm suits pages that show progress and failures themselves.
export function ConfirmDialog({ onConfirm, confirmLabel, cancelLabel = "Отмена", busy, error, closeOnConfirm, ...props }: Omit<ComponentProps<typeof Dialog>, "children"> & {
  onConfirm: () => void; confirmLabel: string; cancelLabel?: string; busy?: boolean; error?: string; closeOnConfirm?: boolean;
}) {
  const confirm = <Button loading={busy} onClick={onConfirm}>{confirmLabel}</Button>;
  return <Dialog {...props}>
    {error && <p className="notice tone-danger" role="alert">{error}</p>}
    <div className="dialog-actions">
      <Modal.Close asChild><Button variant="secondary">{cancelLabel}</Button></Modal.Close>
      {closeOnConfirm ? <Modal.Close asChild>{confirm}</Modal.Close> : confirm}
    </div>
  </Dialog>;
}

export function Tooltip({ label, children }: { label: string; children: ReactElement }) {
  return <Tip.Provider delayDuration={350}>
    <Tip.Root>
      <Tip.Trigger asChild>{children}</Tip.Trigger>
      <Tip.Portal><Tip.Content className="tooltip" sideOffset={6}>{label}</Tip.Content></Tip.Portal>
    </Tip.Root>
  </Tip.Provider>;
}

export function ActionMenu({ trigger, label, items }: {
  trigger: ReactElement;
  label: string;
  items: readonly { label: string; icon?: ReactNode; onSelect: () => void }[];
}) {
  return <Menu.Root>
    <Menu.Trigger asChild>{trigger}</Menu.Trigger>
    <Menu.Portal>
      <Menu.Content className="dropdown" align="end" side="top" sideOffset={8} aria-label={label}>
        {items.map(item => <Menu.Item className="menu-item" key={item.label} onSelect={item.onSelect}>
          {item.label}{item.icon}
        </Menu.Item>)}
      </Menu.Content>
    </Menu.Portal>
  </Menu.Root>;
}
