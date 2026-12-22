import React, { useState } from 'react';

type Props = Omit<React.InputHTMLAttributes<HTMLInputElement>, 'type' | 'value' | 'onChange'> & {
  value: string[];
  onChange: (list: string[]) => void;
};

const split = (text: string) => text.split(',').map(s => s.trim()).filter(Boolean);

// Keeps the text as typed: rebuilding it from the list on every key would swallow a comma just entered
const CommaListInput: React.FC<Props> = ({ value, onChange, ...rest }) => {
  const [text, setText] = useState('');
  const list = value.join(', ');
  return (
    <input
      type="text"
      {...rest}
      value={split(text).join(', ') === list ? text : list}
      onChange={(e) => { setText(e.target.value); onChange(split(e.target.value)); }}
    />
  );
};

export default CommaListInput;
