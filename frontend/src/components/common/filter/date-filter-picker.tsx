import { CalendarIcon } from "lucide-react";

import { cn } from "@/lib/utils";
import { FILTER_WIDTH } from "@/components/common/filter/filter-bar";
import { toWallDate } from "@/lib/business-time";
import { formatDate, toDateInputValue } from "@/lib/formatters";
import { Button } from "@/components/ui/button";
import { Calendar } from "@/components/ui/calendar";
import { Popover, PopoverContent, PopoverTrigger } from "@/components/ui/popover";

interface DateFilterPickerProps {
  value: string | null;
  onChange: (value: string | null) => void;
  placeholder?: string;
  className?: string;
}

export const DateFilterPicker = ({
  value,
  onChange,
  placeholder = "Chọn ngày",
  className,
}: DateFilterPickerProps) => {
  const selected = toWallDate(value);

  return (
    <Popover>
      <PopoverTrigger
        render={
          <Button
            variant="outline"
            data-empty={!selected}
            className={cn(
              "h-10 justify-start gap-2 overflow-hidden text-left font-normal data-[empty=true]:text-muted-foreground",
              FILTER_WIDTH.date,
              className,
            )}
          />
        }
      >
        <CalendarIcon className="shrink-0" />
        <span className="truncate">{selected ? formatDate(selected) : placeholder}</span>
      </PopoverTrigger>
      <PopoverContent className="w-auto p-0">
        <Calendar
          mode="single"
          selected={selected}
          onSelect={(date) => onChange(toDateInputValue(date))}
        />
      </PopoverContent>
    </Popover>
  );
};